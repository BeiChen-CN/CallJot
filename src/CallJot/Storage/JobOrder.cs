using CallJot.Plugins;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase : IJobOrder
{
    public void SaveOrder(IReadOnlyList<Guid> jobs) => WriteTranscript((db, tx) =>
    {
        Execute(db, tx, "DELETE FROM queue_order");
        for (int i = 0; i < jobs.Count; i++)
            Execute(db, tx, "INSERT INTO queue_order(ordinal,job_id) VALUES(@p0,@p1)", i, jobs[i].ToString("N"));
    });

    public Guid[] LoadOrder() => ReadTranscript(db =>
    {
        using var cmd = Sql(db, null, "SELECT job_id FROM queue_order ORDER BY ordinal");
        using var reader = cmd.ExecuteReader();
        var rows = new List<Guid>();
        while (reader.Read()) rows.Add(Guid.Parse(reader.GetString(0)));
        return rows.ToArray();
    });
}
