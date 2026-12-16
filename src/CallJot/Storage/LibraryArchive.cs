using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CallJot.Plugins;
using CallJot.Settings;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase
{
    // Only logical records cross the archive boundary. Paths are leaf names, never source directories.
    private sealed record ArchiveManifest(int Version, AppSettings Settings, ArchivedCall[] Calls);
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
                            new(first.Title ?? "", first.Tags, first.Favorite, first.Pinned));
                    }).ToArray();
                    var manifest = new ArchiveManifest(1, PortableSettings(settings, ""), calls);
                    ValidateArchive(manifest);
                    using var hash = SHA256.Create();
                    using (var stream = new CryptoStream(zip.CreateEntry("manifest.json", CompressionLevel.NoCompression).Open(),
                        hash, CryptoStreamMode.Write))
                        JsonSerializer.Serialize(stream, manifest, ArchiveJson);
                    using var digest = zip.CreateEntry("manifest.sha256", CompressionLevel.NoCompression).Open();
                    digest.Write(Encoding.ASCII.GetBytes(Convert.ToHexString(hash.Hash!)));
                }
                File.Move(temporary, target);
            }
            finally { File.Delete(temporary); }
        }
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

    internal AppSettings Restore(string zipPath, string destination, string? password = null)
    {
        lock (Gate)
        {
            NetworkPolicy.RequireLocal(zipPath);
            NetworkPolicy.RequireLocal(destination);
            using var raw = File.OpenRead(zipPath);
            using var encrypted = password == null ? null : new EncryptedArchiveStream(raw, password, false);
            Stream input = (Stream?)encrypted ?? raw;
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            var manifest = ReadManifest(zip, input.Length);
            var existing = new HashSet<Guid>();
            using (var db = Open())
            using (var command = db.CreateCommand())
            {
                command.CommandText = """
                    SELECT id FROM recordings UNION ALL SELECT id FROM media
                    UNION ALL SELECT id FROM transcript_jobs UNION ALL SELECT id FROM transcript_versions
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
            var notes = new Dictionary<Guid, Dictionary<long, string>>();
            var buffer = new byte[81920];
            if (Path.Exists(child)) throw new IOException("恢复目录已存在。");
            Directory.CreateDirectory(child);
            try
            {
                foreach (var call in manifest.Calls)
                {
                    var recordingId = RestoreId(call.RecordingId);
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
                                if (CopyAndHash(source, output, buffer, item.Bytes) != item.Sha256)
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
                        if (id != version.Id)
                            for (int i = 0; i < version.Lines.Length; i++)
                                version.Lines[i] = version.Lines[i] with { Id = Guid.NewGuid() };
                        versions.Add(version with { Id = id, RecordingId = recordingId, MediaId = mediaIds[version.MediaId] });
                    }
                }
                ImportMany(files, versions, notes);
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
        // Version 1 stores entries uncompressed. Never expand a claimed payload larger than its container.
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
        RetentionDays = 0,
        RequireHello = false,
        Appearance = settings.Appearance with { BackgroundPath = null },
        Island = settings.Island with { Monitor = null },
        Ai = settings.Ai with
        {
            EncryptedKey = null, Url = PortableUrl(settings.Ai.Url), Hotwords = "", AutoTranscribe = false,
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
        if (manifest.Version != 1 || settings.Recording is not { Valid: true } || settings.Island is not { IsValid: true } ||
            settings.Appearance is not { IsValid: true } || settings.Ai is not { EncryptedKey: null } ai || !Enum.IsDefined(ai.Mode) ||
            ai.Url != PortableUrl(ai.Url) || ai.SpeechService != PortableService(ai.SpeechService) ||
            ai.SummaryService != PortableService(ai.SummaryService))
            throw new InvalidDataException("备份版本或设置无效。");
        int entries = 2;
        var recordings = new HashSet<Guid>();
        var media = new Dictionary<Guid, Guid>();
        var versions = new HashSet<Guid>();
        foreach (var call in manifest.Calls)
        {
            if (call == null || call.RecordingId == Guid.Empty || !recordings.Add(call.RecordingId) || call.Media.Length == 0)
                throw new InvalidDataException("备份通话记录无效或重复。");
            foreach (var item in call.Media)
            {
                if (item == null || item.MediaId == Guid.Empty || !media.TryAdd(item.MediaId, call.RecordingId) || !SafeMediaName(item.Name) ||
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
                    version.RecordingId != call.RecordingId || media.GetValueOrDefault(version.MediaId) != call.RecordingId)
                    throw new InvalidDataException("备份转写版本重复或与录音不匹配。");
                ValidateLines(version.Lines);
            }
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

    private static ZipArchiveEntry ArchiveEntry(ZipArchive zip, string name, long? bytes = null)
    {
        var entry = zip.GetEntry(name);
        if (entry == null || bytes.HasValue && bytes != entry.Length) throw new InvalidDataException("备份条目缺失或长度不符。");
        return entry;
    }

    private static string CopyAndHash(Stream input, Stream output, byte[] buffer, long bytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (bytes > 0)
        {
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
