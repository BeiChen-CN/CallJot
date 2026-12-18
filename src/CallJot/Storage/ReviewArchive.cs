using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase
{
    private sealed record ArchivedReview(Guid Recording, bool Protected, string[] Projects, bool Hidden,
        ArchivedDraft[] Drafts, string? Body = null, Guid? CardVersion = null);
    private sealed record ArchivedDraft(Guid Id, Dictionary<Guid, string> Chapters, ArchivedTask[] Tasks, MapNode[]? Map = null);
    private sealed record ArchivedTask(Guid Line, string Title, string Owner, string Due, bool Done, string? Topic = null, string? ReviewedNumbers = null);

    private static ArchivedReview[] ReviewData(SqliteConnection db, ArchivedCall[] calls)
    {
        var reviews = new List<ArchivedReview>();
        foreach (var call in calls)
        {
            string key = call.RecordingId.ToString("N");
            using var protect = Sql(db, null, "SELECT 1 FROM protected_calls WHERE id=@p0", key);
            bool locked = protect.ExecuteScalar() != null;
            using var projects = Sql(db, null, "SELECT project FROM project_calls WHERE recording_id=@p0", key);
            var names = new List<string>();
            using (var rows = projects.ExecuteReader()) while (rows.Read()) names.Add(rows.GetString(0));
            using var card = Sql(db, null, "SELECT body,hidden,version_id FROM review_cards WHERE recording_id=@p0", key);
            string? body = null;
            Guid? cardVersion = null;
            bool hidden = false;
            using (var row = card.ExecuteReader())
                if (row.Read())
                {
                    body = row.IsDBNull(0) ? null : row.GetString(0);
                    hidden = row.GetBoolean(1);
                    cardVersion = row.IsDBNull(2) ? null : Guid.Parse(row.GetString(2));
                }
            var drafts = new List<ArchivedDraft>();
            foreach (var version in call.Versions ?? [])
            {
                string id = version.Id.ToString("N");
                using var map = Sql(db, null, "SELECT nodes FROM mind_maps WHERE version_id=@p0", id);
                var nodes = map.ExecuteScalar() is byte[] data ? JsonSerializer.Deserialize<MapNode[]>(data) : null;
                using var chapters = Sql(db, null, "SELECT line_id,title FROM chapter_starts WHERE version_id=@p0", id);
                Dictionary<Guid, string> titles = [];
                using (var rows = chapters.ExecuteReader()) while (rows.Read()) titles.Add(Guid.Parse(rows.GetString(0)), rows.GetString(1));
                using var tasks = Sql(db, null, "SELECT line_id,title,owner,due,done,topic,body FROM commitments LEFT JOIN tracked_promises USING(version_id,line_id) LEFT JOIN commitment_numbers USING(version_id,line_id) WHERE version_id=@p0", id);
                var actions = new List<ArchivedTask>();
                using (var rows = tasks.ExecuteReader())
                    while (rows.Read()) actions.Add(new(Guid.Parse(rows.GetString(0)), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetBoolean(4),
                        rows.IsDBNull(5) ? null : rows.GetString(5), rows.IsDBNull(6) ? null : rows.GetString(6)));
                if (nodes != null || titles.Count != 0 || actions.Count != 0) drafts.Add(new(version.Id, titles, actions.ToArray(), nodes));
            }
            if (locked || names.Count > 0 || body != null || hidden || drafts.Count > 0)
                reviews.Add(new(call.RecordingId, locked, names.ToArray(), hidden, drafts.ToArray(), body, cardVersion));
        }
        return reviews.ToArray();
    }

    private static void RestoreReview(SqliteConnection db, SqliteTransaction tx, ArchivedReview[] reviews,
        Dictionary<Guid, Guid> recordings, Dictionary<Guid, Guid> versions, Dictionary<(Guid, Guid), Guid> lines,
        Dictionary<Guid, Guid> owners)
    {
        var seen = new HashSet<Guid>();
        foreach (var review in reviews)
        {
            if (review == null || !seen.Add(review.Recording) || !recordings.TryGetValue(review.Recording, out Guid mapped))
                throw new InvalidDataException("回顾资料来源错误。");
            string key = mapped.ToString("N");
            if (review.Protected) Execute(db, tx, "INSERT INTO protected_calls VALUES(@p0)", key);
            foreach (var project in review.Projects)
            {
                if (string.IsNullOrWhiteSpace(project) || project.Length > 90 || project.Any(char.IsControl)) throw new InvalidDataException("项目名称无效。");
                Execute(db, tx, "INSERT INTO project_calls VALUES(@p0,@p1)", project, key);
            }
            string Version(Guid original) => owners.GetValueOrDefault(original) == review.Recording && versions.TryGetValue(original, out var id)
                ? id.ToString("N") : throw new InvalidDataException("回顾资料的转写版本不匹配。");
            if (review.Hidden || review.Body != null)
                Execute(db, tx, "INSERT INTO review_cards VALUES(@p0,@p1,@p2,@p3)", key, review.CardVersion is Guid id ? Version(id) : null, review.Body, review.Hidden);
            foreach (var draft in review.Drafts)
            {
                if (draft == null) throw new InvalidDataException("备份缺少逐字稿。");
                string version = Version(draft.Id);
                Guid Line(Guid source) => lines.TryGetValue((draft.Id, source), out var mappedLine) ? mappedLine : throw new InvalidDataException("原句不属于该转写版本。");
                if (draft.Map != null)
                {
                    MapNode ConvertNode(MapNode node, bool leaf)
                    {
                        if (node == null || string.IsNullOrWhiteSpace(node.Text) || leaf && node.Children.Length > 0)
                            throw new InvalidDataException("导图层级无效。");
                        return node with { Line = Line(node.Line), Children = node.Children.Select(n => ConvertNode(n, true)).ToArray() };
                    }
                    Execute(db, tx, "INSERT INTO mind_maps VALUES(@p0,@p1)", version, JsonSerializer.SerializeToUtf8Bytes(draft.Map.Select(n => ConvertNode(n, false))));
                }
                foreach (var (line, title) in draft.Chapters)
                    Execute(db, tx, "INSERT INTO chapter_starts VALUES(@p0,@p1,@p2)", version, Line(line).ToString("N"), title);
                foreach (var task in draft.Tasks)
                {
                    if (task == null || string.IsNullOrWhiteSpace(task.Title)) throw new InvalidDataException("待办缺少标题。");
                    string line = Line(task.Line).ToString("N");
                    Execute(db, tx, "INSERT INTO commitments VALUES(@p0,@p1,@p2,@p3,@p4,@p5)", version, line, task.Title, task.Owner, task.Due, task.Done);
                    if (task.Topic != null) Execute(db, tx, "INSERT INTO tracked_promises VALUES(@p0,@p1,@p2)", task.Topic, version, line);
                    if (task.ReviewedNumbers?.Length > 2000) throw new InvalidDataException("待办核对数字过长。");
                    if (task.ReviewedNumbers != null) Execute(db, tx, "INSERT INTO commitment_numbers VALUES(@p0,@p1,@p2)", version, line, task.ReviewedNumbers);
                }
            }
        }
    }
}
