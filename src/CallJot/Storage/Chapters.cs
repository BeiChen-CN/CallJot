using CallJot.Plugins;
using CallJot.Playback;

namespace CallJot.Storage;

internal sealed record Chapter(TranscriptLine First, string Title)
{
    public override string ToString() => $"{RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(First.StartMs))} · {Title}";

    internal static Chapter[] Propose(TranscriptVersion version)
    {
        string[] topics = ["预算", "报价", "费用", "需求", "交付", "合同", "会议", "时间", "下一步", "总结", "结论"];
        var entries = new List<Chapter>();
        long lastEnd = 0;
        string? previous = null;
        foreach (var line in version.Lines.Where(l => l.Precision == TimingPrecision.Segment).OrderBy(l => l.StartMs))
        {
            string? topic = Array.Find(topics, line.Text.Contains);
            var interval = entries.Count == 0 ? 0 : line.StartMs - entries[^1].First.StartMs;
            if (entries.Count == 0 || interval >= 15000 && (line.StartMs - lastEnd > 6000 || topic != null && topic != previous || interval > 300000))
            {
                entries.Add(new(line, topic ?? string.Concat(line.Text.EnumerateRunes().Take(18))));
                previous = topic;
            }
            lastEnd = Math.Max(lastEnd, line.EndMs);
        }
        return entries.ToArray();
    }
}

internal sealed partial class LibraryDatabase
{
    internal Chapter[] Chapters(TranscriptVersion version)
    {
        lock (Gate)
        {
            using var db = Open();
            using var cmd = Sql(db, null, "SELECT line_id,title FROM chapter_starts WHERE version_id=@p0", version.Id.ToString("N"));
            using var reader = cmd.ExecuteReader();
            var saved = new Dictionary<Guid, string>();
            while (reader.Read()) saved.Add(Guid.Parse(reader.GetString(0)), reader.GetString(1));
            return saved.Count == 0 ? Chapter.Propose(version) : version.Lines.Where(l => saved.ContainsKey(l.Id)).OrderBy(l => l.StartMs)
                .Select(l => new Chapter(l, saved[l.Id])).ToArray();
        }
    }

    internal void SaveChapters(TranscriptVersion version, IReadOnlyList<Chapter> chapters, bool adopt)
    {
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var stored = ReadVersions(db, version.MediaId, tx).FirstOrDefault(v => v.Id == version.Id) ?? throw new IOException("该版本已移除。");
            var timed = stored.Lines.Where(l => l.Precision == TimingPrecision.Segment).ToDictionary(l => l.Id);
            if (chapters.Count == 0 || chapters[0].First.StartMs != timed.Values.Min(l => l.StartMs)) throw new InvalidDataException("请选择首个有时码的分句。");
            var key = version.Id.ToString("N");
            Execute(db, tx, "DELETE FROM chapter_starts WHERE version_id=@p0", key);
            long last = -1;
            foreach (var chapter in chapters)
            {
                if (chapter.First.StartMs <= last || timed.GetValueOrDefault(chapter.First.Id) != chapter.First ||
                    string.IsNullOrWhiteSpace(chapter.Title) || chapter.Title.Length > 100) throw new InvalidDataException("章节内容或时间范围无效。");
                last = chapter.First.StartMs;
                Execute(db, tx, "INSERT INTO chapter_starts VALUES(@p0,@p1,@p2)", key, chapter.First.Id.ToString("N"), chapter.Title.Trim());
            }
            if (adopt)
            {
                var media = version.MediaId.ToString("N");
                var conclusions = timed.Values.Where(l => l.Text.Contains("结论") || l.Text.Contains("决定") || l.Text.Contains("确认"));
                foreach (var line in chapters.Select(c => c.First).Concat(conclusions))
                {
                    long ticks = checked(line.StartMs * TimeSpan.TicksPerMillisecond);
                    if (Execute(db, tx, """
                        INSERT INTO bookmarks(media_id,ticks,note) SELECT @p0,@p1,@p3 WHERE
                        EXISTS(SELECT 1 FROM media WHERE id=@p0 AND duration_ticks>@p1) AND
                        NOT EXISTS(SELECT 1 FROM bookmarks WHERE media_id=@p0 AND abs(ticks-@p1)<@p2)
                        """, media, ticks, PlaybackHistory.MinimumGap.Ticks, "自动建议 · " + line.Text) == 1)
                        Execute(db, tx, "INSERT INTO suggested_bookmarks VALUES(@p0,@p1)", media, ticks);
                }
            }
            tx.Commit();
        }
    }
}
