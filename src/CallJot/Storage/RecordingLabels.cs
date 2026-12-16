using CallJot.Plugins;
using System.Globalization;

namespace CallJot.Storage;

internal sealed record RecordingLabels(string Title, string Tags, bool Favorite, bool Pinned)
{
    internal static RecordingLabels Suggest(RecordingFile file, TranscriptVersion? version)
    {
        string body = version?.Lines.Length > 0 ? string.Join(' ', version.Lines.Select(line => line.Text)) : version?.Text ?? file.Text ?? "";
        string[] topics = ["会议", "项目", "交付", "合同", "报价", "客户", "预算", "需求", "日程", "面试", "采购", "培训", "售后", "发票", "物流", "旅行", "健康", "家庭", "学习"];
        var tags = topics.Where(body.Contains).Take(5).ToArray();
        string candidate = body.Split(['。', '？', '！', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .OrderByDescending(line => tags.Count(line.Contains)).FirstOrDefault() ?? "";
        var title = new StringInfo(candidate);
        return new(file.Title ?? (title.LengthInTextElements > 36 ? title.SubstringByTextElements(0, 36) : candidate),
            file.Tags.Length == 0 ? string.Join('、', tags) : file.Tags, file.Favorite, file.Pinned);
    }

    internal RecordingLabels Normalize()
    {
        string[] tags = Tags.Split(['、', ',', '，', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (Title.Length > 128 || Title.Any(char.IsControl) || tags.Length > 20 || tags.Any(tag => tag.Length > 32 || tag.Any(char.IsControl)))
            throw new ArgumentException("标题最多 128 字，标签最多 20 个，每个最多 32 字。");
        return this with { Title = Title.Trim(), Tags = string.Join('、', tags) };
    }
}

internal sealed partial class LibraryDatabase
{
    internal void SetLabels(RecordingFile file, RecordingLabels labels)
    {
        var clean = labels.Normalize();
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var id = file.RecordingId.ToString("N");
            Execute(db, tx, "INSERT OR REPLACE INTO recording_labels VALUES(@p0,@p1,@p2,@p3,@p4)", id,
                clean.Title.Length == 0 ? null : clean.Title, clean.Tags, clean.Favorite, clean.Pinned);
            Execute(db, tx, "INSERT OR IGNORE INTO search_pending SELECT id FROM media WHERE recording_id=@p0", id);
            tx.Commit();
        }
    }
}
