namespace Orisumi.Capture.Segments;

// The browser needs the last positive request on other streams. Snapshots need the
// first observation in the same active period. Both use the same set of evidence.
public readonly record struct XFollowObservation(string Stream, long Seq, long At, string Key, bool Present,
    long Started, long ReadAt)
{
    public static IEnumerable<XFollowObservation> Read(string stream, IEnumerable<string> paths)
    {
        const string sql = """
            SELECT seq,at,key,present,started_at,read_at,unknown,1 AS is_state
            FROM follow WHERE op='set'
            UNION ALL
            SELECT seq,at,account||'/'||user_id,action='follow',started_at,NULL,NULL,0
            FROM action WHERE action IN ('follow','unfollow') AND user_id IS NOT NULL
            UNION ALL
            SELECT p.seq,p.at,CASE WHEN p.list='following' THEN p.account||'/'||u.value ELSE u.value||'/'||p.account END,
                   1,p.started_at,NULL,NULL,0
            FROM people_read p CROSS JOIN json_each(p.user_ids) u
            WHERE p.list IN ('following','followers','verified_followers') AND p.account<>u.value
            ORDER BY seq
            """;
        var starts = new Dictionary<string, long>();
        foreach (var row in SegmentRows.Read(paths, sql))
        {
            var at = row.GetInt64(1);
            var key = row.GetString(2);
            var started = row.Number(4);
            var read = row.Number(5);
            if (row.GetBoolean(7))
            {
                // Only sparse state rows inherit timestamps. An import has its own read time.
                if (started is long s) starts[key] = s;
                else if (SegmentDb.Names(row.Text(6)).Contains("started_at")) starts.Remove(key);
                else if (read == null && starts.TryGetValue(key, out var prior)) started = prior;
            }
            yield return new(stream, row.GetInt64(0), at, key, row.Number(3) != 0, started ?? read ?? at, read ?? at);
        }
    }
}
