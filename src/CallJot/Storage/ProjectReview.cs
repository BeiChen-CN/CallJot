using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CallJot.Plugins;
using CallJot.Settings;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase
{
    internal string[] Projects() => ReadTranscript(db =>
    {
        using var sql = Sql(db, null, "SELECT DISTINCT project FROM project_calls ORDER BY project");
        using var rows = sql.ExecuteReader();
        var names = new List<string>();
        while (rows.Read()) names.Add(rows.GetString(0));
        return names.ToArray();
    });
    internal HashSet<Guid> ProjectMembers(string name) => ReadTranscript(db =>
    {
        using var sql = Sql(db, null, "SELECT recording_id FROM project_calls WHERE project=@p0", name);
        using var rows = sql.ExecuteReader();
        var result = new HashSet<Guid>();
        while (rows.Read()) result.Add(Guid.Parse(rows.GetString(0)));
        return result;
    });

    internal void SetProject(string name, IReadOnlySet<Guid> selection) => WriteTranscript((db, tx) =>
    {
        name = name.Trim();
        if (name.Length is 0 or > 90 || name.Any(char.IsControl)) throw new ArgumentException("请填写项目名称。");
        Execute(db, tx, "DELETE FROM project_calls WHERE project=@p0", name);
        foreach (var id in selection)
            if (Execute(db, tx, """
                INSERT INTO project_calls SELECT @p0,r.id FROM recordings r WHERE r.id=@p1
                AND NOT EXISTS(SELECT 1 FROM protected_calls WHERE id=r.id)
                AND NOT EXISTS(SELECT 1 FROM review_cards WHERE recording_id=r.id AND hidden=1)
                AND EXISTS(SELECT 1 FROM media WHERE recording_id=r.id AND original_path IS NULL)
                """, name, id.ToString("N")) != 1) throw new IOException("项目包含已移除或不允许回顾的录制。");
    });

    internal void ExportBundle(string target, IReadOnlyList<BundlePart> selected, CancellationToken token)
    {
        if (selected.Count == 0 || Path.Exists(target)) throw new IOException("请选择内容并使用新文件名。");
        NetworkPolicy.RequireLocal(target);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var checks = new Dictionary<string, string>();
        void CheckSources()
        {
            var permitted = Review(ProjectReview.AllDates(selected.Select(p => p.File.RecordingId))).ToDictionary(c => c.File.MediaId);
            foreach (var part in selected)
            {
                if (!permitted.TryGetValue(part.File.MediaId, out var current) || current.Draft?.Id != part.Version ||
                    current.File.ModifiedTicks != part.File.ModifiedTicks || current.File.Path != part.File.Path ||
                    part.Screenshot is TimeSpan at && (BookmarkImage(part.File.MediaId, at).Image is not { } png || !png.SequenceEqual(part.Data!)))
                    throw new IOException("所选内容或授权已变化，请重新预览。");
            }
        }
        try
        {
            CheckSources();
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                var index = new StringBuilder("# 通话报告\n\n");
                var buffer = new byte[81920];
                foreach (var item in selected)
                {
                    token.ThrowIfCancellationRequested();
                    if (Path.GetFileName(item.Name) != item.Name || item.Name.Contains(':') || checks.ContainsKey(item.Name)) throw new InvalidDataException("重复或无效的包内路径。");
                    if (item.Data == null) NetworkPolicy.RequireLocal(item.File.Path);
                    using Stream source = item.Data == null ? File.OpenRead(item.File.Path) : new MemoryStream(item.Data, false);
                    if (item.Data == null)
                    {
                        if (source.Length != item.File.Bytes || File.GetLastWriteTimeUtc(item.File.Path).Ticks != item.File.ModifiedTicks)
                            throw new IOException("原录制已变化。");
                    }
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    using var destination = zip.CreateEntry(item.Name, CompressionLevel.Fastest).Open();
                    int n;
                    while ((n = source.Read(buffer)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        hash.AppendData(buffer, 0, n);
                        destination.Write(buffer, 0, n);
                    }
                    checks[item.Name] = Convert.ToHexString(hash.GetHashAndReset());
                    index.AppendLine($"- [{item.Name}]({item.Name})");
                }
                using (var writer = new StreamWriter(zip.CreateEntry("index.md").Open())) writer.Write(index);
                using var manifest = zip.CreateEntry("checksums.json").Open();
                JsonSerializer.Serialize(manifest, checks);
            }
            using (var zip = ZipFile.OpenRead(temp))
            {
                foreach (var (name, digest) in checks)
                {
                    token.ThrowIfCancellationRequested();
                    using var stream = zip.GetEntry(name)?.Open() ?? throw new InvalidDataException("报告包缺少附件");
                    if (Convert.ToHexString(SHA256.HashData(stream)) != digest) throw new InvalidDataException("附件校验失败");
                }
            }
            lock (Gate)
            {
                CheckSources();
                token.ThrowIfCancellationRequested();
                File.Move(temp, target);
            }
        }
        finally { File.Delete(temp); }
    }
}

internal sealed record BundlePart(RecordingFile File, Guid? Version, string Name, byte[]? Data, TimeSpan? Screenshot = null)
{
    internal long Size => Data?.LongLength ?? File.Bytes;
    public override string ToString() => $"{Name} · {RecordingFile.FormatSize(Size)} · {(Data == null || Screenshot != null ? "未经遮蔽" : "文字需复核")}";
}

internal static class ProjectReview
{
    internal static ReviewScope AllDates(IEnumerable<Guid> ids) => new(ids.ToHashSet(), DateOnly.MinValue, new DateOnly(9999, 12, 30), TimeZoneInfo.Utc);
    internal static ReviewCitation[] Compare(IEnumerable<ReviewCall> calls)
    {
        var results = new List<ReviewCitation>();
        foreach (var topic in new[] { "需求", "报价", "交付", "截止", "预算" })
        {
            var group = calls.Where(c => !c.Hidden && c.File.OriginalPath == null && !c.File.Protected && c.Draft != null).OrderBy(c => c.File.Created)
                .SelectMany(c => c.Draft!.Lines.Where(l => l.Text.Contains(topic, StringComparison.Ordinal)).Select(l => new ReviewCitation(c, l, topic))).ToArray();
            bool changed = group.Select(c => c.Call.File.RecordingId).Distinct().Skip(1).Any() && group.Select(c => c.Line.Text).Distinct().Skip(1).Any();
            results.AddRange(changed ? group.Select(c => c with { Detail = topic + " · 表述不同，请核对是否冲突" }) : group);
        }
        return results.ToArray();
    }

    internal static IEnumerable<BundlePart> Parts(LibraryDatabase db, IEnumerable<ReviewCall> calls)
    {
        int number = 0;
        foreach (var call in calls.Where(c => !c.File.Protected && !c.Hidden && c.File.OriginalPath == null))
        {
            string prefix = $"call-{++number:D3}";
            var file = call.File;
            if (call.Draft is { } draft)
            {
                var options = new ExportOptions { Metadata = false, IncludeNotes = false, IncludeBookmarks = false, MaskNumbers = true, SpeakerLabels = false };
                foreach (var extension in new[] { ".md", ".srt" })
                {
                    if (extension == ".srt" && (draft.Lines.Length == 0 || draft.Lines.Any(l => l.Precision != TimingPrecision.Segment || l.EndMs <= l.StartMs))) continue;
                    var body = TranscriptExport.Prepare(file, draft, extension, options).Text;
                    yield return new(file, draft.Id, prefix + extension, Encoding.UTF8.GetBytes(body));
                }
            }
            if (file.Playable && !NetworkPolicy.IsNetworkPath(file.Path)) yield return new(file, call.Draft?.Id, prefix + Path.GetExtension(file.Path), null);
            foreach (var mark in file.Bookmarks)
                if (db.BookmarkImage(file.MediaId, mark).Image is { } png) yield return new(file, call.Draft?.Id, $"{prefix}-{mark.Ticks}.png", png, mark);
        }
    }
}
