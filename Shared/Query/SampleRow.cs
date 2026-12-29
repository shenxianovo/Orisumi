using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Query;

// Read one stream in segment order. Raw queries use the stored declaration. Site queries
// project selected fields through the current schema, including columns absent in old segments.
internal sealed record SampleRow(long Seq, long At, long Run, string Key, string Op, bool Contiguous,
    Dictionary<string, object?> Fields, string[] Unknown, string[] Cleared)
{
    internal bool Repeated => Contiguous && Op == "carry";
    internal Dictionary<string, (FieldObservation Time, bool Inherited)> Confirmations { get; } = [];

    internal static IEnumerable<SampleRow> Read(IEnumerable<string> paths, string table, string[]? projection = null,
        long? before = null, IEnumerable<string>? keys = null, Func<string, string[]>? beginSegment = null)
    {
        var selected = keys == null ? null : new JsonArray(keys.Select(k => (JsonNode?)k).ToArray()).ToJsonString();
        int? previous = null;
        foreach (var path in paths)
        {
            var number = SegmentFileName.Parse(Path.GetFileName(path))!.Value.SegmentNo;
            var contiguous = previous + 1 == number;
            previous = number;
            using var db = projection == null ? SegmentDb.Open(path) : SegmentRows.Open(path);
            using var cmd = db.CreateCommand();
            cmd.Execute("BEGIN");
            var fields = projection ?? beginSegment?.Invoke(path) ?? RawTable.Units(db, table).Keys.ToArray();
            var columns = string.Concat(fields.Select(f => ",v." + SegmentDb.Identifier(f)));
            var cleared = SegmentDb.Columns(db, table).ContainsKey("cleared") ? "v.cleared" : "NULL";
            // A delayed delivery can predate rollover. Only inherited distinguishes it from a copy.
            var join = contiguous ? " AND c.inherited=0" : "";
            var filter = contiguous ? " AND (v.op!='carry' OR c.field IS NOT NULL)" : "";
            if (before.HasValue)
            {
                join += " AND c.observed_at<$to";
                filter += " AND v.at<$to";
                cmd.Parameters.AddWithValue("$to", before.Value);
            }
            if (selected != null)
            {
                filter += " AND v.key IN (SELECT value FROM json_each($keys))";
                cmd.Parameters.AddWithValue("$keys", selected);
            }
            cmd.CommandText = $"""
                SELECT v.seq,v.at,v.run,v.key,v.op,v.unknown,{cleared},
                       c.field,c.requested_at,c.observed_at,c.confirmed_run,c.inherited{columns}
                FROM {SegmentDb.Identifier(table)} v LEFT JOIN _confirmed c ON c.value_seq=v.seq{join}
                WHERE 1{filter} ORDER BY v.seq
                """;
            using var r = cmd.ExecuteReader();
            SampleRow? row = null;
            while (r.Read())
            {
                SegmentDb.ReadCancellation.Value.ThrowIfCancellationRequested();
                var seq = r.GetInt64(0);
                if (row?.Seq != seq)
                {
                    if (row != null) yield return row;
                    var unknown = SegmentDb.Names(r.Text(5));
                    var empty = SegmentDb.Names(r.Text(6));
                    row = new(seq, r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetString(4), contiguous,
                        Patch(r, fields, 12, unknown, empty), unknown, empty);
                }
                if (r.Text(7) is string field && row.Fields.ContainsKey(field))
                    row.Confirmations[field] = (new(r.Number(8), r.GetInt64(9), r.GetInt64(10)), r.GetBoolean(11));
            }
            if (row != null) yield return row;
        }
    }

    internal static Dictionary<string, object?> Patch(SqliteDataReader r, string[] fields, int offset, string[] unknown, string[] cleared)
    {
        var patch = new Dictionary<string, object?>();
        for (var i = 0; i < fields.Length; i++)
            if (!r.IsDBNull(i + offset)) patch[fields[i]] = r.GetValue(i + offset);
            else if (unknown.Contains(fields[i]) || cleared.Contains(fields[i])) patch[fields[i]] = null;
        return patch;
    }
}
