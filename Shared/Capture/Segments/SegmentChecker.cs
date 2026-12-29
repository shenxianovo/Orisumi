using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Capture.Segments;

public sealed record SegmentInfo(string Category, string StreamId, string Source, int SegmentNo, int Revision,
    string SchemaHash, long? SealedAt, long? SeqMin, long? SeqMax);
public sealed record SegmentCheckResult(bool Valid, string Path, SegmentInfo? Segment, IReadOnlyList<string> Errors);

public static class SegmentChecker
{
    public static SegmentCheckResult Check(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[20];
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                file.ReadExactly(header);
            if (!header[..16].SequenceEqual("SQLite format 3\0"u8))
                return new(false, path, null, ["Invalid SQLite file header"]);
            var rollback = header[18] == 1 && header[19] == 1;
            var hasSidecar = File.Exists(path + "-wal") || File.Exists(path + "-journal");
            // DELETE-mode files never create -wal/-shm under normal ReadOnly locking. For a WAL-mode file with no
            // active -wal, use immutable=1 to avoid creating sidecars on offline/read-only files, and retry once
            // with full WAL locking if a live writer modifies the file concurrently.
            if (!rollback && !hasSidecar)
            {
                var before = new FileInfo(path);
                var beforeStamp = (before.Length, before.LastWriteTimeUtc.Ticks);
                var result = CheckOnce(path, rollback, immutable: true);
                var after = new FileInfo(path);
                var changed = File.Exists(path + "-wal") || (after.Length, after.LastWriteTimeUtc.Ticks) != beforeStamp;
                return changed ? CheckOnce(path, rollback, immutable: false) : result;
            }
            return CheckOnce(path, rollback, immutable: false);
        }
        catch (EndOfStreamException) { return new(false, path, null, ["Incomplete SQLite file header"]); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(false, path, null, [e.Message]);
        }
    }

    private static SegmentCheckResult CheckOnce(string path, bool rollback, bool immutable)
    {
        var errors = new List<string>();
        SegmentInfo? info = null;
        try
        {
            using var db = SegmentDb.Open(path, immutable: immutable);
            using var cmd = db.CreateCommand();
            cmd.Execute("BEGIN");
            foreach (var message in Strings(cmd, "PRAGMA integrity_check"))
                if (message != "ok") errors.Add($"integrity_check: {message}");
            var tables = Strings(cmd, "SELECT name FROM sqlite_schema WHERE type='table'").ToHashSet();
            foreach (var table in SegmentSchema.Tables.Except(tables)) errors.Add($"Missing table: {table}");
            if (errors.Count == 0)
            {
                if ((long)cmd.Scalar("SELECT count(*) FROM _readme WHERE singleton=1 AND length(trim(text))>0")! != 1)
                    errors.Add("Missing _readme text");
                if ((long)cmd.Scalar("SELECT count(*) FROM _segment")! != 1) throw new InvalidDataException("Expected one _segment row");
                long? eventMin = null, eventMax = null, observedMin = null, observedMax = null;
                cmd.CommandText = """
                    SELECT category,stream_id,source,segment_no,revision,schema_hash,sealed_at,seq_min,seq_max,
                      contract_version,singleton,event_time_min,event_time_max,observed_time_min,observed_time_max,write_version FROM _segment
                    """;
                using (var row = cmd.ExecuteReader())
                {
                    row.Read();
                    info = new(row.GetString(0), row.GetString(1), row.GetString(2), checked((int)row.GetInt64(3)),
                        checked((int)row.GetInt64(4)), row.GetString(5), row.Number(6), row.Number(7), row.Number(8));
                    if (row.GetValue(9) is not long contract || contract != SegmentContract.Version)
                        throw new InvalidDataException($"Unsupported contract_version {row.GetValue(9)}, expected {SegmentContract.Version}");
                    if (row.GetInt64(10) != 1) errors.Add("Invalid _segment singleton");
                    eventMin = row.Number(11);
                    eventMax = row.Number(12);
                    observedMin = row.Number(13);
                    observedMax = row.Number(14);
                    if (row.GetValue(15) is not long version || version < 0) errors.Add("Invalid _segment.write_version");
                }
                if ((eventMin == null) != (eventMax == null) || eventMin > eventMax)
                    errors.Add("Invalid event_time bounds");
                if ((observedMin == null) != (observedMax == null) || observedMin > observedMax)
                    errors.Add("Invalid observed_time bounds");
                Store.ValidateSegmentSource(info.Category, info.Source);
                SegmentContract.CheckDeclarations(db, path, info.Category, info.Source);
                if (!Store.IsStreamId(info.StreamId) || info.SegmentNo is < 1 or > 999999 || info.Revision < 1)
                    errors.Add("Invalid _segment identity");
                if (SegmentFileName.Parse(Path.GetFileName(path)) is { } file && (file.SegmentNo != info.SegmentNo || file.Revision != info.Revision))
                    errors.Add("File name disagrees with _segment number or revision");
                if (info.SealedAt != null && !rollback) errors.Add("Sealed segment journal_mode must be DELETE");
                var schema = SegmentSchema.Read(db, info.Category, info.Source);
                if (schema.SchemaHash != info.SchemaHash) errors.Add("schema_hash mismatch");
                CheckTables(db, schema, errors);
                CheckSequences(db, tables, info, eventMin, eventMax, observedMin, observedMax, errors);
                if (cmd.Scalar("PRAGMA foreign_key_check") != null) errors.Add("foreign_key_check failed");
            }
        }
        catch (EndOfStreamException) { errors.Add("Incomplete SQLite file header"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException or
            ArgumentException or InvalidCastException or OverflowException or FormatException or InvalidOperationException)
        {
            errors.Add(e.Message);
        }
        return new(errors.Count == 0, path, info, errors);
    }

    private static List<string> Strings(SqliteCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        using var rows = cmd.ExecuteReader();
        var result = new List<string>();
        while (rows.Read()) result.Add(rows.GetString(0));
        return result;
    }

    private static void CheckTables(SqliteConnection db, StreamSchema schema, List<string> errors)
    {
        using var expected = new SqliteConnection("Data Source=:memory:");
        expected.Open();
        using var create = expected.CreateCommand();
        SegmentSchema.Create(create, schema);
        var mismatches = new HashSet<string>();
        foreach (var name in SegmentSchema.Tables.Concat(schema.Kinds.Select(k => k.Name)))
        {
            if (!SegmentDb.Columns(expected, name).SequenceEqual(SegmentDb.Columns(db, name)))
            {
                errors.Add($"Column declaration mismatch: {name}");
                mismatches.Add(name);
            }
            if (!SegmentDb.ForeignKeys(expected, name).SequenceEqual(SegmentDb.ForeignKeys(db, name)))
            {
                errors.Add($"Foreign key declaration mismatch: {name}");
                mismatches.Add(name);
            }
        }
        using (var domain = db.CreateCommand())
        {
            foreach (var name in new[] { "_kinds", "_confirmed", "_segment" })
            {
                const string sql = "SELECT sql FROM sqlite_schema WHERE type='table' AND name=$p0";
                if (domain.Scalar(sql, name) is not string actual || create.Scalar(sql, name) is not string expectedSql ||
                    actual.ReplaceLineEndings() != expectedSql.ReplaceLineEndings())
                    errors.Add($"Table declaration mismatch: {name}");
            }
            if (!mismatches.Contains("channel") &&
                domain.Scalar("SELECT 1 FROM channel WHERE available IS NOT NULL AND available NOT IN (0,1) LIMIT 1") != null)
                errors.Add("Invalid channel.available value");
            if (!mismatches.Contains("_runs") && domain.Scalar("""
                SELECT 1 FROM _runs WHERE (stopped_at IS NULL) != (stop_reason IS NULL)
                  OR (stop_reason IS NOT NULL AND stop_reason NOT IN ('completed','failed'))
                  OR ((stop_reason IS 'failed') != (error IS NOT NULL)) LIMIT 1
                """) != null)
                errors.Add("Invalid _runs stop_reason/error state");
            if (!mismatches.Contains("_kinds") &&
                domain.Scalar("SELECT 1 FROM _kinds WHERE carry NOT IN (0,1) LIMIT 1") != null)
                errors.Add("Invalid _kinds.carry value");
        }
        var confirmations = new Dictionary<long, List<(string Field, FieldObservation Observation, bool Inherited)>>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                SELECT c.value_seq,c.field,c.requested_at,c.observed_at,r.run,c.inherited
                FROM _confirmed c LEFT JOIN _runs r ON c.confirmed_run=r.run
                """;
            using var row = cmd.ExecuteReader();
            while (row.Read())
            {
                if (row[0] is not long seq || row[1] is not string field || row[2] is not (long or DBNull) ||
                    row[3] is not long at || at < 0 || row[4] is not long run)
                {
                    errors.Add("Invalid _confirmed value or confirmed_run");
                    continue;
                }
                if (row[5] is not (0L or 1L))
                {
                    errors.Add($"Invalid _confirmed.inherited at seq {seq}");
                    continue;
                }
                if (!confirmations.TryGetValue(seq, out var fields)) confirmations[seq] = fields = [];
                fields.Add((field, new(row.Number(2), at, run), row.GetBoolean(5)));
            }
        }
        foreach (var kind in schema.Kinds.Where(k => !mismatches.Contains(k.Name) &&
            (k.Shape == KindShape.State || k.Groups.Any())))
        {
            var fieldsByName = kind.Fields.ToDictionary(f => f.Name);
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT * FROM {SegmentDb.Identifier(kind.Name)}";
            using var row = cmd.ExecuteReader();
            while (row.Read())
            {
                var seq = row["seq"];
                var op = kind.Shape == KindShape.State ? row["op"] as string : "set";
                if (op is not ("set" or "gone" or "carry")) errors.Add($"{kind.Name} seq {seq}: invalid op");
                var mentioned = new HashSet<string>();
                string[] lists = kind.Shape == KindShape.Event ? [] : kind.HasCleared ? ["unknown", "cleared"] : ["unknown"];
                foreach (var list in lists)
                {
                    if (row[list] is not (string or DBNull)) errors.Add($"{kind.Name} seq {seq}: invalid {list} list");
                    foreach (var field in SegmentDb.Names(row[list] as string))
                    {
                        if (!fieldsByName.TryGetValue(field, out var spec) || !mentioned.Add(field) || row[field] != DBNull.Value ||
                            (list == "cleared" && spec.IsText))
                            errors.Add($"{kind.Name} seq {seq}: invalid {list} field {field}");
                    }
                }
                if (op == "gone") continue;
                if (kind.Observation == ObservationKind.Sampled && confirmations.Remove((long)seq, out var fields))
                {
                    var at = (long)row["at"];
                    var requested = fieldsByName.ContainsKey(FieldObservation.RequestedAtColumn) ? row[FieldObservation.RequestedAtColumn] as long? : null;
                    foreach (var (field, observation, inherited) in fields)
                    {
                        if (!fieldsByName.ContainsKey(field) || (!mentioned.Contains(field) && row[field] == DBNull.Value))
                            errors.Add($"Invalid _confirmed field {kind.Name}.{field} at seq {seq}");
                        if (inherited && op != "carry")
                            errors.Add($"Invalid _confirmed.inherited for {kind.Name}.{field} at seq {seq}");
                        if (observation.Order.CompareTo(FieldObservation.OrderOf(requested, at)) < 0)
                            errors.Add($"Invalid _confirmed order for {kind.Name}.{field} at seq {seq}");
                    }
                }
                try { kind.ValidateTogether(name => mentioned.Contains(name) || row[name] != DBNull.Value); }
                catch (ArgumentException e) { errors.Add($"{kind.Name} seq {seq}: {e.Message}"); }
            }
        }
        foreach (var seq in confirmations.Keys)
            errors.Add($"Invalid _confirmed.value_seq {seq}: no sampled state value");
    }

    private static void CheckSequences(SqliteConnection db, IEnumerable<string> tables, SegmentInfo info,
        long? eventMin, long? eventMax, long? observedMin, long? observedMax, List<string> errors)
    {
        if ((info.SeqMin == null) != (info.SeqMax == null) || info.SeqMin > info.SeqMax) errors.Add("Invalid seq bounds");
        var seen = new HashSet<long>();
        long? actualSeqMin = null, actualSeqMax = null, actualObsMin = null, actualObsMax = null;
        foreach (var table in tables)
        {
            var columns = SegmentDb.Columns(db, table);
            if (!columns.ContainsKey("seq")) continue;
            var timeCol = columns.ContainsKey("at") ? "at" : columns.ContainsKey("start_at") ? "start_at" : null;
            using var cmd = db.CreateCommand();
            cmd.CommandText = timeCol == null
                ? $"SELECT seq FROM {SegmentDb.Identifier(table)}"
                : $"SELECT seq,{timeCol} FROM {SegmentDb.Identifier(table)}";
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                var seq = rows.GetInt64(0);
                if (!seen.Add(seq)) errors.Add($"Duplicate seq {seq} in {table}");
                actualSeqMin = Math.Min(actualSeqMin ?? seq, seq);
                actualSeqMax = Math.Max(actualSeqMax ?? seq, seq);
                if (info.SeqMin != null && info.SeqMax != null && (seq < info.SeqMin || seq > info.SeqMax))
                    errors.Add($"Out of bounds seq {seq} in {table}");
                if (timeCol != null && !rows.IsDBNull(1))
                {
                    var at = rows.GetInt64(1);
                    actualObsMin = Math.Min(actualObsMin ?? at, at);
                    actualObsMax = Math.Max(actualObsMax ?? at, at);
                }
            }
        }
        if (eventMin != null && eventMax != null)
        {
            using var cov = db.CreateCommand();
            cov.CommandText = "SELECT start_at, end_at FROM _coverage";
            using var rows = cov.ExecuteReader();
            while (rows.Read())
            {
                var s = rows.GetInt64(0);
                var e = rows.Number(1);
                if (s < eventMin || s > eventMax || (e != null && (e < eventMin || e > eventMax)))
                    errors.Add("event_time bounds do not enclose _coverage interval");
            }
        }
        if (seen.Count == 0)
        {
            if (info.SeqMin != null || info.SeqMax != null) errors.Add("Non-empty seq bounds for empty segment");
            if (observedMin != null || observedMax != null) errors.Add("Non-empty observed_time bounds for empty segment");
            return;
        }
        if (info.SeqMin != null && info.SeqMin != actualSeqMin) errors.Add($"seq_min mismatch: header {info.SeqMin}, actual {actualSeqMin}");
        if (info.SeqMax != null && info.SeqMax != actualSeqMax) errors.Add($"seq_max mismatch: header {info.SeqMax}, actual {actualSeqMax}");
        using var confirmations = db.CreateCommand();
        if (confirmations.Scalar("SELECT max(observed_at) FROM _confirmed") is long last)
        {
            // Replacing a confirmation can remove an extreme timestamp, e.g. after a clock rollback.
            var first = (long)confirmations.Scalar("SELECT min(observed_at) FROM _confirmed")!;
            if (observedMin > first || observedMin > actualObsMin || observedMax < last || observedMax < actualObsMax)
                errors.Add("observed_time bounds do not enclose facts and _confirmed");
            return;
        }
        if (observedMin != null && observedMin != actualObsMin) errors.Add($"observed_time_min mismatch: header {observedMin}, actual {actualObsMin}");
        if (observedMax != null && observedMax != actualObsMax) errors.Add($"observed_time_max mismatch: header {observedMax}, actual {actualObsMax}");
    }
}
