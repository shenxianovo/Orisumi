using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Orisumi.Capture.Segments;

// Per-stream evidence for negative observations. Read each list as one page, then
// keep only the latest request for each flag rather than retaining every list entry.
public sealed class XEngagementHistory
{
    private const string Sql = """
        SELECT seq,at,started_at,key,liked,bookmarked,unknown,NULL AS event,NULL AS ids
        FROM engagement WHERE op='set' AND seq>$from AND seq<=$to
        UNION ALL
        SELECT seq,at,started_at,account||'/'||post_id,NULL,NULL,NULL,action,NULL
        FROM action WHERE action IN ('like','unlike','bookmark','unbookmark') AND post_id IS NOT NULL
            AND seq>$from AND seq<=$to
        UNION ALL
        SELECT seq,at,started_at,account,NULL,NULL,NULL,list,post_ids
        FROM list_read WHERE list IN ('likes','bookmarks') AND seq>$from AND seq<=$to
        ORDER BY seq
        """;

    private readonly Dictionary<string, long> starts = new();
    private readonly Dictionary<(string Key, string Flag), (long Started, bool Present)> latest = new();
    private long through;

    public XEngagementHistory(IEnumerable<string> paths)
    {
        foreach (var row in SegmentRows.Read(paths, Sql, 0, long.MaxValue)) Apply(row);
    }

    // The active segment changes on every delivery. Read only committed rows, on the
    // existing transaction, so a failed delivery can never put the cache ahead of disk.
    public void Refresh(SegmentRound round)
    {
        if (through >= round.InitialSequence) return;
        using var query = round.CreateCommand();
        query.CommandText = Sql;
        query.Parameters.AddWithValue("$from", through);
        query.Parameters.AddWithValue("$to", round.InitialSequence);
        using var row = query.ExecuteReader();
        while (row.Read()) Apply(row);
        through = round.InitialSequence;
    }

    public (long Started, bool Present)? Latest(string key, string flag) =>
        latest.TryGetValue((key, flag), out var value) ? value : null;

    private void Apply(SqliteDataReader row)
    {
        var key = row.GetString(3);
        var started = row.Number(2);
        var at = row.GetInt64(1);
        switch (row.Text(7))
        {
            case "likes" or "bookmarks":
                var flag = row.GetString(7) == "likes" ? "liked" : "bookmarked";
                using (var ids = JsonDocument.Parse(row.GetString(8)))
                    foreach (var id in ids.RootElement.EnumerateArray())
                        Observe(key + "/" + id.GetString(), flag, started ?? at, true);
                break;
            case string action:
                Observe(key, action is "like" or "unlike" ? "liked" : "bookmarked", started ?? at, action is "like" or "bookmark");
                break;
            default:
                if (started is long s) starts[key] = s;
                else if (SegmentDb.Names(row.Text(6)).Contains("started_at")) starts.Remove(key);
                else if (starts.TryGetValue(key, out var prior)) started = prior;
                if (row.Number(4) is long like) Observe(key, "liked", started ?? at, like == 1);
                if (row.Number(5) is long mark) Observe(key, "bookmarked", started ?? at, mark == 1);
                break;
        }
    }

    private void Observe(string key, string flag, long started, bool present)
    {
        var id = (key, flag);
        if (!latest.TryGetValue(id, out var old) || started >= old.Started) latest[id] = (started, present);
    }
}
