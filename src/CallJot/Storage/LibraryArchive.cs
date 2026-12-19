using System.Buffers.Binary;
using System.Drawing;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CallJot.Plugins;
using CallJot.Settings;
using Microsoft.Data.Sqlite;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase
{
    // Only logical records cross the archive boundary. Paths are leaf names, never source directories.
    private sealed record ArchiveManifest(int Version, AppSettings Settings, ArchivedCall[] Calls,
        ArchivedImage[]? BookmarkImages = null, SummaryRevision[]? Summaries = null, ArchivedReview[]? Reviews = null);
    private sealed record ArchivedImage(Guid MediaId, long Ticks, bool Hidden, int Bytes, string Sha256, string? Ocr = null);
    private const int MaxImageBytes = 64 * 1024 * 1024; // Capture limits all pictures in a call to 64 MiB.
    private sealed record ArchivedCall(Guid RecordingId, string Source, DateTimeOffset Created, ArchivedMedia[] Media,
        string? Contact = null, bool? SplitChannels = null, string? Text = null, string? Summary = null,
        TranscriptVersion[]? Versions = null, RecordingLabels? Labels = null);
    private sealed record ArchivedMedia(Guid MediaId, string Name, long Bytes, long ModifiedTicks, string Status,
        TimeSpan Resume, TimeSpan[] Bookmarks, bool Missing, TimeSpan? Length = null, string? OriginalName = null,
        string? Sha256 = null, Dictionary<long, string>? BookmarkNotes = null, bool TextOnly = false);

    private static readonly JsonSerializerOptions ArchiveJson = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal void Backup(string zipPath, AppSettings settings, string? password = null)
    {
        lock (Gate)
        {
            NetworkPolicy.RequireLocal(zipPath);
            string target = Path.GetFullPath(zipPath);
            if (Path.Exists(target)) throw new IOException("备份文件已存在，请选择新文件名。");
            string parent = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(parent);
            string temporary = Path.Combine(parent, $"{Guid.NewGuid():N}.tmp");
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var encrypted = password == null ? null : new EncryptedArchiveStream(output, password, true))
                using (var zip = new ZipArchive((Stream?)encrypted ?? output, ZipArchiveMode.Create, true))
                {
                    var buffer = new byte[81920];
                    using var db = Open();
                    var versions = ReadVersions(db).ToLookup(v => v.RecordingId);
                    var notes = ReadBookmarkNotes(db).ToLookup(n => n.MediaId);
                    var calls = Rows(db, null, false).Where(f => f.OriginalPath == null).Concat(Rows(db, null, true)).GroupBy(f => f.RecordingId).Select(group =>
                    {
                        var first = group.First();
                        var media = group.Select(file => BackupMedia(zip, file, buffer) with
                        {
                            TextOnly = file.TextOnly,
                            BookmarkNotes = notes.Contains(file.MediaId) ? notes[file.MediaId].ToDictionary(n => n.Ticks, n => n.Note) : null
                        }).ToArray();
                        return new ArchivedCall(group.Key, first.Source, first.Created, media, first.Contact,
                            first.SplitChannels, first.Text, first.Summary, versions.Contains(group.Key) ? versions[group.Key].ToArray() : null,
                            RecordingLabels.From(first));
                    }).ToArray();
                    var manifest = new ArchiveManifest(2, PortableSettings(settings, ""), calls, BackupImages(db, zip), ReadSummaries(db).ToArray(), ReviewData(db, calls));
                    WriteManifest(zip, manifest);
                }
                File.Move(temporary, target);
            }
            finally { File.Delete(temporary); }
        }
    }

    private static void WriteManifest(ZipArchive zip, ArchiveManifest manifest)
    {
        ValidateArchive(manifest);
        using var hash = SHA256.Create();
        using (var stream = new CryptoStream(zip.CreateEntry("manifest.json", CompressionLevel.NoCompression).Open(),
            hash, CryptoStreamMode.Write))
            JsonSerializer.Serialize(stream, manifest, ArchiveJson);
        using var digest = zip.CreateEntry("manifest.sha256", CompressionLevel.NoCompression).Open();
        digest.Write(Encoding.ASCII.GetBytes(Convert.ToHexString(hash.Hash!)));
    }

    private static ArchivedMedia BackupMedia(ZipArchive zip, RecordingFile file, byte[] buffer)
    {
        var item = new ArchivedMedia(file.MediaId, file.Name, file.Bytes, file.ModifiedTicks, file.StoredStatus ?? file.Status, file.Resume,
            file.Bookmarks, file.Missing, file.Length, Path.GetFileName(file.OriginalPath));
        if (file.Missing) return item;
        if (NetworkPolicy.Offline && NetworkPolicy.IsNetworkPath(file.Path)) throw new IOException("离线模式下无法备份网络文件。");
        using var source = File.OpenRead(file.Path);
        long modified = File.GetLastWriteTimeUtc(file.Path).Ticks;
        if (source.Length != file.Bytes || file.ModifiedTicks != 0 && file.ModifiedTicks != modified)
            throw new IOException("录音已发生变化，请刷新资料库后重新备份。");
        using var output = zip.CreateEntry(MediaEntry(item), CompressionLevel.NoCompression).Open();
        return item with { ModifiedTicks = modified, Sha256 = CopyAndHash(source, output, buffer, file.Bytes) };
    }

    private static ArchivedImage[] BackupImages(SqliteConnection db, ZipArchive zip, string? recording = null)
    {
        // Removing a bookmark can leave its frame behind. Only include current bookmarks, even when hidden.
        using var query = Sql(db, null, """
            SELECT media_id, ticks, hidden, length(png), png, body
            FROM bookmark_images JOIN bookmarks USING(media_id,ticks) LEFT JOIN bookmark_ocr USING(media_id,ticks)
            WHERE @p0 IS NULL OR media_id IN (SELECT id FROM media WHERE recording_id=@p0)
            """, recording);
        using var rows = query.ExecuteReader();
        var images = new List<ArchivedImage>();
        while (rows.Read())
        {
            if (rows.GetInt64(3) is <= 0 or > MaxImageBytes || rows[4] is not byte[] png)
                throw new InvalidDataException("书签截图缺失或大小无效，请检查资料库。");
            ValidatePng(png);
            var image = new ArchivedImage(Guid.Parse(rows.GetString(0)), rows.GetInt64(1), rows.GetBoolean(2),
                png.Length, Convert.ToHexString(SHA256.HashData(png)), rows.IsDBNull(5) ? null : rows.GetString(5));
            using var output = zip.CreateEntry(ImageEntry(image), CompressionLevel.NoCompression).Open();
            output.Write(png);
            images.Add(image);
        }
        return images.ToArray();
    }

    private static void ValidatePng(byte[] png)
    {
        // Bound decoded dimensions before handing a compressed image to the system decoder.
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        ReadOnlySpan<byte> end = [0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130];
        if (png.Length < 45 || !png.AsSpan().StartsWith(signature) || !png.AsSpan().EndsWith(end) ||
            !png.AsSpan(8, 8).SequenceEqual("\0\0\0\rIHDR"u8))
            throw new InvalidDataException("书签截图不是完整的 PNG 图片。");
        long width = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16));
        long height = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20));
        if (width == 0 || height == 0 || width > 64_000_000 / height)
            throw new InvalidDataException("书签截图尺寸无效。");
        try
        {
            using var stream = new MemoryStream(png, writable: false);
            using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
        }
        catch (Exception e) when (e is ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
        {
            throw new InvalidDataException("书签截图已损坏。", e);
        }
    }

    internal AppSettings Restore(string zipPath, string destination, string? password = null)
    {
        NetworkPolicy.RequireLocal(zipPath);
        NetworkPolicy.RequireLocal(destination);
        using var raw = File.OpenRead(zipPath);
        using var encrypted = password == null ? null : new EncryptedArchiveStream(raw, password, false);
        Stream input = (Stream?)encrypted ?? raw;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        var manifest = ReadManifest(zip, input.Length);
        return RestoreContents(zip, manifest, destination);
    }

    private AppSettings RestoreContents(ZipArchive zip, ArchiveManifest manifest, string destination, CancellationToken token = default)
    {
        lock (Gate)
        {
            var existing = new HashSet<Guid>();
            using (var db = Open())
            using (var command = db.CreateCommand())
            {
                command.CommandText = """
                    SELECT id FROM recordings UNION ALL SELECT id FROM media
                    UNION ALL SELECT id FROM transcript_jobs UNION ALL SELECT id FROM transcript_versions
                    UNION ALL SELECT id FROM summary_revisions
                    """;
                using var reader = command.ExecuteReader();
                while (reader.Read()) existing.Add(Guid.Parse(reader.GetString(0)));
            }

            Guid RestoreId(Guid id)
            {
                while (!existing.Add(id)) id = Guid.NewGuid();
                return id;
            }

            string child = Path.Combine(Path.GetFullPath(destination), $"CallJot-{Guid.NewGuid():N}");
            var settings = PortableSettings(manifest.Settings, child);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new List<RecordingFile>();
            var versions = new List<TranscriptVersion>();
            var mediaIds = new Dictionary<Guid, Guid>();
            var versionIds = new Dictionary<Guid, Guid>();
            var recordingIds = new Dictionary<Guid, Guid>();
            var versionOwners = new Dictionary<Guid, Guid>();
            var lineIds = new Dictionary<(Guid, Guid), Guid>();
            var notes = new Dictionary<Guid, Dictionary<long, string>>();
            var buffer = new byte[81920];
            if (Path.Exists(child)) throw new IOException("恢复目录已存在。");
            Directory.CreateDirectory(child);
            try
            {
                foreach (var call in manifest.Calls)
                {
                    var recordingId = RestoreId(call.RecordingId);
                    recordingIds.Add(call.RecordingId, recordingId);
                    foreach (var item in call.Media)
                    {
                        var mediaId = RestoreId(item.MediaId);
                        mediaIds.Add(item.MediaId, mediaId);
                        if (item.BookmarkNotes != null) notes.Add(mediaId, item.BookmarkNotes);
                        string path = item.OriginalName == null
                            ? Path.Combine(child, UniqueArchiveName(item, names))
                            : Path.Combine(child, "Trash", mediaId.ToString("N"), item.Name);
                        long modified = item.ModifiedTicks;
                        if (!item.Missing)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                            using (var source = zip.GetEntry(MediaEntry(item))!.Open())
                            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                                if (CopyAndHash(source, output, buffer, item.Bytes, token) != item.Sha256)
                                    throw new InvalidDataException("备份媒体摘要校验失败。");
                            File.SetLastWriteTimeUtc(path, new DateTime(modified, DateTimeKind.Utc));
                            modified = File.GetLastWriteTimeUtc(path).Ticks;
                            if (item.Status == "中断") File.Open(path + ".interrupted", FileMode.CreateNew).Dispose();
                        }
                        files.Add(new RecordingFile(path, item.Length, item.Bytes, item.Status)
                        {
                            RecordingId = recordingId, MediaId = mediaId, Source = call.Source, Contact = call.Contact,
                            Title = call.Labels?.Title is { Length: > 0 } title ? title : null, Tags = call.Labels?.Tags ?? "",
                            Favorite = call.Labels?.Favorite == true, Pinned = call.Labels?.Pinned == true,
                            LabelColor = call.Labels?.Color ?? 0,
                            Created = call.Created, SplitChannels = call.SplitChannels, Text = call.Text, Summary = call.Summary,
                            Resume = item.Resume, Bookmarks = item.Bookmarks, Missing = item.Missing, ModifiedTicks = modified,
                            TextOnly = item.TextOnly,
                            OriginalPath = item.OriginalName == null ? null : Path.Combine(child, item.OriginalName)
                        });
                    }
                    if (call.Versions == null) continue;
                    foreach (var version in call.Versions)
                    {
                        var id = RestoreId(version.Id);
                        versionIds.Add(version.Id, id);
                        versionOwners.Add(version.Id, call.RecordingId);
                        for (int i = 0; i < version.Lines.Length; i++)
                        {
                            var previous = version.Lines[i];
                            if (id != version.Id) version.Lines[i] = previous with { Id = Guid.NewGuid() };
                            lineIds.Add((version.Id, previous.Id), version.Lines[i].Id);
                        }
                        versions.Add(version with { Id = id, RecordingId = recordingId, MediaId = mediaIds[version.MediaId] });
                    }
                }
                using var db = Open();
                using var tx = db.BeginTransaction();
                foreach (var file in files) Insert(db, tx, file, notes.GetValueOrDefault(file.MediaId));
                var withHistory = (manifest.Summaries ?? []).Select(s => versionIds[s.VersionId]).ToHashSet();
                foreach (var version in versions) InsertVersion(db, tx, version, seedSummary: !withHistory.Contains(version.Id));
                foreach (var summary in manifest.Summaries ?? [])
                    InsertSummary(db, tx, summary with { Id = RestoreId(summary.Id), VersionId = versionIds[summary.VersionId] });
                RestoreReview(db, tx, manifest.Reviews ?? [], recordingIds, versionIds, lineIds, versionOwners);
                foreach (var image in manifest.BookmarkImages ?? [])
                {
                    // Keep only one attachment in memory. Never extract an archive path to disk.
                    byte[] png = new byte[image.Bytes];
                    using var source = zip.GetEntry(ImageEntry(image))!.Open();
                    source.ReadExactly(png);
                    if (source.ReadByte() != -1 || Convert.ToHexString(SHA256.HashData(png)) != image.Sha256)
                        throw new InvalidDataException("备份书签截图摘要校验失败。");
                    ValidatePng(png);
                    Execute(db, tx, "INSERT INTO bookmark_images(media_id,ticks,png,hidden) VALUES(@p0,@p1,@p2,@p3)",
                        mediaIds[image.MediaId].ToString("N"), image.Ticks, png, image.Hidden);
                    if (image.Ocr != null)
                        Execute(db, tx, "INSERT INTO bookmark_ocr VALUES(@p0,@p1,@p2)", mediaIds[image.MediaId].ToString("N"), image.Ticks, image.Ocr);
                }
                token.ThrowIfCancellationRequested();
                tx.Commit();
                return settings;
            }
            catch
            {
                Directory.Delete(child, true);
                throw;
            }
        }
    }

    private static ArchiveManifest ReadManifest(ZipArchive zip, long archiveBytes)
    {
        // Both versions store entries uncompressed. Never expand a claimed payload larger than its container.
        foreach (var entry in zip.Entries)
        {
            if (entry.IsEncrypted || entry.Length < 0 || entry.Length != entry.CompressedLength || entry.Length > archiveBytes)
                throw new InvalidDataException("备份条目大小无效。");
            archiveBytes -= entry.Length;
        }
        Span<byte> expected = stackalloc byte[64];
        using (var digest = ArchiveEntry(zip, "manifest.sha256", expected.Length).Open()) digest.ReadExactly(expected);
        var entryManifest = ArchiveEntry(zip, "manifest.json");
        using (var stream = entryManifest.Open())
            if (Convert.ToHexString(SHA256.HashData(stream)) != Encoding.ASCII.GetString(expected))
                throw new InvalidDataException("备份清单摘要校验失败。");
        using var json = entryManifest.Open();
        ArchiveManifest manifest;
        try { manifest = JsonSerializer.Deserialize<ArchiveManifest>(json, ArchiveJson) ?? throw new JsonException(); }
        catch (JsonException e) { throw new InvalidDataException("备份清单格式错误。", e); }
        ValidateArchive(manifest, zip);
        return manifest;
    }

    private static AppSettings PortableSettings(AppSettings settings, string directory) => settings with
    {
        OutputDirectory = directory,
        MicrophoneDeviceId = null,
        Sources = new(),
        Contacts = [],
        Vault = new(),
        WatchFolder = "",
        Siyuan = new(),
        // Channel-specific and file-system grants are never restored from another computer.
        PreviewPlugins = false,
        PreviewAi = new(),
        RetentionDays = 0,
        CompressionDays = 0,
        RequireHello = false,
        Appearance = settings.Appearance with { BackgroundPath = null },
        Island = settings.Island with { Monitor = null },
        Ai = settings.Ai with
        {
            EncryptedKey = null, Url = PortableUrl(settings.Ai.Url), Hotwords = "", AutoTranscribe = false, AutoReview = false, CudaReserveMiB = 0,
            SpeechService = PortableService(settings.Ai.SpeechService), SummaryService = PortableService(settings.Ai.SummaryService)
        }
    };

    private static ModelService? PortableService(ModelService? service) => service == null ? null :
        service with { EncryptedKey = null, Url = PortableUrl(service.Url) };

    private static string PortableUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) ? url : "";

    private static void ValidateArchive(ArchiveManifest manifest, ZipArchive? zip = null)
    {
        var settings = manifest.Settings;
        if (manifest is not ({ Version: 1, BookmarkImages: null } or { Version: 2, BookmarkImages: not null }) ||
            settings.Recording is not { Valid: true } || settings.Island is not { IsValid: true } ||
            settings.Appearance is not { IsValid: true } || settings.Ai is not { EncryptedKey: null } ai || !Enum.IsDefined(ai.Mode) ||
            ai.Url != PortableUrl(ai.Url) || ai.SpeechService != PortableService(ai.SpeechService) ||
            ai.SummaryService != PortableService(ai.SummaryService))
            throw new InvalidDataException("备份版本或设置无效。");
        int entries = 2;
        var recordings = new HashSet<Guid>();
        var media = new Dictionary<Guid, (Guid RecordingId, TimeSpan[] Bookmarks)>();
        var versions = new HashSet<Guid>();
        foreach (var call in manifest.Calls)
        {
            if (call == null || call.RecordingId == Guid.Empty || !recordings.Add(call.RecordingId) || call.Media.Length == 0)
                throw new InvalidDataException("备份通话记录无效或重复。");
            if (call.Labels is { } labels && (uint)labels.Color >= RecordingLabels.Colors.Length)
                throw new InvalidDataException("备份录制色标无效。");
            foreach (var item in call.Media)
            {
                if (item == null || item.MediaId == Guid.Empty || !media.TryAdd(item.MediaId, (call.RecordingId, item.Bookmarks)) ||
                    !SafeMediaName(item.Name) ||
                    item.OriginalName != null && !SafeMediaName(item.OriginalName) || item.Bytes < 0 ||
                    item.ModifiedTicks < 0 || item.ModifiedTicks > DateTime.MaxValue.Ticks || item.Length < TimeSpan.Zero ||
                    item.Resume < TimeSpan.Zero || item.Bookmarks.Any(t => t < TimeSpan.Zero) ||
                    (item.Missing ? item.Sha256 != null : item.Sha256 is not { Length: 64 } ||
                        item.ModifiedTicks < DateTime.FromFileTimeUtc(0).Ticks))
                    throw new InvalidDataException("备份媒体记录或文件名无效。");
                for (int i = 1; i < item.Bookmarks.Length; i++)
                    if (item.Bookmarks[i] <= item.Bookmarks[i - 1]) throw new InvalidDataException("备份书签重复或顺序无效。");
                if (item.BookmarkNotes?.Any(n => string.IsNullOrWhiteSpace(n.Value) ||
                    Array.BinarySearch(item.Bookmarks, TimeSpan.FromTicks(n.Key)) < 0) == true)
                    throw new InvalidDataException("备份备注与书签不匹配。");
                if (!item.Missing && zip != null)
                {
                    ArchiveEntry(zip, MediaEntry(item), item.Bytes);
                    entries++;
                }
            }
            if (call.Versions == null) continue;
            foreach (var version in call.Versions)
            {
                if (version == null || version.Id == Guid.Empty || !versions.Add(version.Id) ||
                    version.RecordingId != call.RecordingId || media.GetValueOrDefault(version.MediaId).RecordingId != call.RecordingId)
                    throw new InvalidDataException("备份转写版本重复或与录音不匹配。");
                ValidateLines(version.Lines);
            }
        }
        if (manifest.Summaries is { Length: > 0 } history)
        {
            var ids = new HashSet<Guid>();
            var latest = new Dictionary<Guid, string>();
            foreach (var item in history)
            {
                if (item == null || item.Id == Guid.Empty || !ids.Add(item.Id) || !versions.Contains(item.VersionId) || string.IsNullOrWhiteSpace(item.Text))
                    throw new InvalidDataException("摘要历史来源无效或重复。");
                latest[item.VersionId] = item.Text;
            }
            foreach (var version in manifest.Calls.SelectMany(c => c.Versions ?? []))
                if (latest.TryGetValue(version.Id, out string? text) && text != version.Summary) throw new InvalidDataException("摘要历史与逐字稿不匹配。");
        }
        var images = new HashSet<(Guid, long)>();
        foreach (var image in manifest.BookmarkImages ?? [])
        {
            if (image == null || image.Bytes is <= 0 or > MaxImageBytes || image.Sha256 is not { Length: 64 } ||
                image.Ocr != null && (image.Hidden || string.IsNullOrWhiteSpace(image.Ocr)) ||
                !media.TryGetValue(image.MediaId, out var owner) || !images.Add((image.MediaId, image.Ticks)) ||
                Array.BinarySearch(owner.Bookmarks, TimeSpan.FromTicks(image.Ticks)) < 0)
                throw new InvalidDataException("备份截图无效、重复或与书签不匹配。");
            if (zip != null) ArchiveEntry(zip, ImageEntry(image), image.Bytes);
            entries++;
        }
        if (zip != null && entries != zip.Entries.Count) throw new InvalidDataException("备份条目与清单不一致。");
    }

    private static bool SafeMediaName(string name) => name.Length <= 255 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        RecordingStore.Supports(Path.GetExtension(name)) && !Regex.IsMatch(name,
            @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³]) *\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string UniqueArchiveName(ArchivedMedia item, HashSet<string> names)
    {
        if (names.Add(item.Name)) return item.Name;
        string stem = Path.GetFileNameWithoutExtension(item.Name), extension = Path.GetExtension(item.Name);
        for (int copy = 2; ; copy++)
        {
            string name = $"{stem} ({copy}){extension}";
            if (name.Length > 255) name = $"{item.MediaId:N} ({copy}){extension}";
            if (names.Add(name)) return name;
        }
    }

    private static string MediaEntry(ArchivedMedia item) => $"media/{item.MediaId:N}{Path.GetExtension(item.Name)}";
    private static string ImageEntry(ArchivedImage image) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"images/{image.MediaId:N}/{image.Ticks}.png");

    private static ZipArchiveEntry ArchiveEntry(ZipArchive zip, string name, long? bytes = null)
    {
        var entry = zip.GetEntry(name);
        if (entry == null || bytes.HasValue && bytes != entry.Length) throw new InvalidDataException("备份条目缺失或长度不符。");
        return entry;
    }

    private static string CopyAndHash(Stream input, Stream output, byte[] buffer, long bytes, CancellationToken token = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (bytes > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, bytes));
            if (count == 0) throw new InvalidDataException("备份媒体不完整。");
            hash.AppendData(buffer, 0, count);
            output.Write(buffer, 0, count);
            bytes -= count;
        }
        if (input.ReadByte() != -1) throw new InvalidDataException("备份媒体长度不符。");
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
