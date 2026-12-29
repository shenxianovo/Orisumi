using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Capture.Segments;

internal sealed record FactStream(string Id, string[] Paths, DatabaseHost Host, string[] Missing)
{
    internal sealed record Run(long Id, long Start, string? Identity, long? Confirmed, long? Stop, string? Reason, string? Error, string? Config);

    internal IEnumerable<SegmentGroup> ContiguousGroups() => SegmentFolder.ContiguousGroups(Paths);

    internal string? SegmentFor(long seq)
    {
        foreach (var path in Paths)
        {
            using var db = SegmentDb.Open(path);
            using var cmd = db.CreateCommand();
            if (cmd.Scalar("SELECT 1 FROM _segment WHERE $p0 BETWEEN seq_min AND seq_max", seq) != null) return path;
        }
        return null;
    }

    // Keep the entire run for provenance across rollover, including its pre-query history.
    internal IReadOnlyList<string> RunSegments(long from, long to)
    {
        var segments = new List<(string Path, long Run)>();
        var active = new HashSet<long>();
        foreach (var path in Paths)
        foreach (var row in SegmentRows.Read([path], "SELECT run,started_at,coalesce(stopped_at,confirmed_until_at) FROM _runs"))
        {
            var run = row.GetInt64(0);
            segments.Add((path, run));
            if (row.GetInt64(1) < to && row.Number(2) >= from) active.Add(run);
        }
        return segments.Where(s => active.Contains(s.Run)).Select(s => s.Path).Distinct().ToArray();
    }

    internal Dictionary<long, Run> Runs()
    {
        var runs = new Dictionary<long, Run>();
        foreach (var r in SegmentRows.Read(Paths, """
            SELECT run,started_at,collector_identity,confirmed_until_at,stopped_at,stop_reason,error,config_json FROM _runs ORDER BY run
            """))
        {
            var id = r.GetInt64(0);
            runs.TryGetValue(id, out var previous);
            var confirmed = (previous?.Confirmed, r.Number(3)) switch
            {
                (long a, long b) => Math.Max(a, b),
                (long a, null) => a,
                (null, long b) => b,
                _ => (long?)null
            };
            runs[id] = new(id, previous?.Start ?? r.GetInt64(1), previous?.Identity ?? r.Text(2),
                confirmed, r.Number(4) ?? previous?.Stop, r.Text(5) ?? previous?.Reason,
                r.Text(6) ?? previous?.Error, r.Text(7) ?? previous?.Config);
        }
        return runs;
    }

    internal static IEnumerable<FactStream> Read(Store store, string source)
    {
        foreach (var stream in store.FactStreams(source))
        {
            var segments = store.LatestSegments("facts", source, stream);
            if (segments.Count == 0) continue;
            var present = segments.Select(s => s.File.SegmentNo).ToHashSet();
            var maxSeg = segments[^1].File.SegmentNo;
            var missing = new List<string>();
            for (var n = 1; n <= maxSeg; n++)
                if (!present.Contains(n)) missing.Add($"segment {n:D6}");

            DatabaseHost? host = null;
            var paths = new string[segments.Count];
            for (var i = 0; i < segments.Count; i++)
            {
                var (path, file) = segments[i];
                var segHost = ReadHost(path, source, stream, file);
                if (host is null) host = segHost;
                else if (segHost != host)
                    throw new InvalidDataException($"流 {source}/{stream} 的分段主机身份不一致：{path}");
                paths[i] = path;
            }
            yield return new(stream, paths, host!.WithLocalPointer(store, "facts", source, stream), missing.ToArray());
        }
    }

    private static DatabaseHost ReadHost(string path, string source, string stream, SegmentFileName file)
    {
        try
        {
            using var db = SegmentDb.Open(path);
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT category,source,stream_id,segment_no,revision,platform,hardware_uuid,machine_guid,contract_version
                FROM _segment WHERE (SELECT count(*) FROM _segment)=1
                """;
            using var row = cmd.ExecuteReader();
            if (!row.Read() || row.GetString(0) != "facts" || row.GetString(1) != source ||
                row.GetString(2) != stream || row.GetInt64(3) != file.SegmentNo || row.GetInt64(4) != file.Revision)
                throw new InvalidDataException($"流 {source}/{stream} 的分段路径与 _segment 不符：{path}");
            if (row.GetValue(8) is not long version)
                throw new InvalidDataException($"缺少分段契约：{path}");
            SegmentContract.CheckVersion(version, path);
            SegmentContract.CheckDeclarations(db, path, "facts", source);
            return new(row.GetString(5), row.Text(6), row.Text(7));
        }
        catch (SqliteException e)
        {
            throw new InvalidDataException($"无法读取流 {source}/{stream} 的分段 {path}：{e.Message}", e);
        }
    }
}

internal static class SegmentRows
{
    // A segment keeps the tables and columns it was written with, while queries name those of the current declaration.
    // Temporary views named after the tables fill the difference: a missing column reads as NULL, a missing table as empty.
    // Code that must tell "not declared yet" from NULL (raw tables) opens the segment itself.
    internal static SqliteConnection Open(string path)
    {
        var db = SegmentDb.Open(path);
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT category,source,contract_version FROM _segment";
            StreamSchema? schema;
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read() || row.GetValue(2) is not long version)
                    throw new InvalidDataException($"缺少分段契约：{path}");
                SegmentContract.CheckVersion(version, path);
                SegmentContract.CheckDeclarations(db, path, row.GetString(0), row.GetString(1));
                schema = DeclaredSchemas.For(row.GetString(0), row.GetString(1));
            }
            if (schema == null) return db;

            cmd.CommandText = "SELECT t.name,c.name FROM sqlite_schema t, pragma_table_xinfo(t.name) c WHERE t.type='table'";
            var stored = new HashSet<(string Table, string Column)>();
            using (var rows = cmd.ExecuteReader())
                while (rows.Read()) stored.Add((rows.GetString(0), rows.GetString(1)));
            foreach (var kind in schema.Kinds)
            {
                var missing = kind.ColumnNames.Where(c => !stored.Contains((kind.Name, c)))
                    .Select(c => $"NULL AS {SegmentDb.Identifier(c)}").ToArray();
                if (missing.Length == 0) continue;
                var table = SegmentDb.Identifier(kind.Name);
                var rest = stored.Contains((kind.Name, "seq")) ? $",* FROM main.{table}" : " WHERE 0";
                cmd.Execute($"CREATE TEMP VIEW {table} AS SELECT {string.Join(',', missing)}{rest}");
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    // Consume each row before advancing the reader. Only one segment is opened at a time.
    internal static IEnumerable<SqliteDataReader> Read(IEnumerable<string> paths, string sql, long? from = null, long? to = null)
    {
        foreach (var path in paths)
        {
            using var db = Open(path);
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            if (from.HasValue) cmd.Parameters.AddWithValue("$from", from.Value);
            if (to.HasValue) cmd.Parameters.AddWithValue("$to", to.Value);
            using var row = cmd.ExecuteReader();
            var token = SegmentDb.ReadCancellation.Value;
            while (row.Read())
            {
                token.ThrowIfCancellationRequested();
                yield return row;
            }
        }
    }
}
