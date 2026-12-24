using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;

namespace Orisumi.Query;

internal sealed record SourceInventory(string Source, int Streams, int Segments, string[] Missing,
    IEnumerable<KindInventory> Kinds);

internal sealed class KindInventory(string kind)
{
    internal string Kind => kind;
    internal long Rows;
    internal Dictionary<string, (long Min, long Max)> Times { get; } = [];
}

internal static class GenericReader
{
    private sealed record Table(string Kind, string[] Fields, string From);

    // A snapshot can mention dates well outside the segment's event and observation bounds.
    private static IEnumerable<Table> Tables(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT k.name,k.shape,f.name FROM _kinds k
            LEFT JOIN _fields f ON f.kind=k.name AND f.unit='utc_ms'
            ORDER BY k.name,f.name
            """;
        using var rows = cmd.ExecuteReader();
        var fields = new Dictionary<(string Kind, string Shape), List<string>>();
        while (rows.Read())
        {
            var key = (rows.GetString(0), rows.GetString(1));
            if (!fields.TryGetValue(key, out var names)) fields.Add(key, names = []);
            if (rows.Text(2) is { } field) names.Add(field);
        }
        foreach (var ((kind, shape), names) in fields)
        {
            var from = $"FROM {SegmentDb.Identifier(kind)} WHERE " + (shape == "event" ? "1" : "op != 'carry'");
            yield return new(kind, [.. names, "at"], from);
        }
    }

    internal static void Read(string source, IReadOnlyList<FactStream> streams, DeviceDays days,
        Func<string, bool>? include = null)
    {
        if (days.Events is { } events)
        {
            ReadEvents(source, streams, days.Range, events, include == null ? null : kind => include(kind) && events.Names(kind));
            return;
        }
        foreach (var (axis, at, _) in Entries(source, streams, days.Range, include))
        {
            var counts = days.At(at).Rows;
            if (!counts.TryGetValue(source, out var byField)) counts.Add(source, byField = []);
            byField[axis] = byField.GetValueOrDefault(axis) + 1;
        }
    }

    internal static IEnumerable<(string Axis, long At, FactRef Ref)> Entries(string source,
        IReadOnlyList<FactStream> streams, QueryRange range, Func<string, bool>? include = null)
    {
        foreach (var stream in streams)
        foreach (var path in stream.Paths)
        {
            using var db = SegmentDb.Open(path);
            using var cmd = db.CreateCommand();
            cmd.Parameters.AddWithValue("$from", range.From);
            cmd.Parameters.AddWithValue("$to", range.To);
            foreach (var table in Tables(db))
            {
                if (include?.Invoke(table.Kind) == false) continue;
                var columns = table.Fields.Select(SegmentDb.Identifier).ToArray();
                var axes = table.Fields.Select(f => $"{table.Kind}.{f}").ToArray();
                var filter = string.Join(" OR ", columns.Select(c => $"({c} >= $from AND {c} < $to)"));
                cmd.CommandText = $"SELECT seq,{string.Join(',', columns)} {table.From} AND ({filter})";
                using var rows = cmd.ExecuteReader();
                while (rows.Read())
                {
                    var address = new FactRef(source, stream.Id, rows.GetInt64(0));
                    for (var i = 0; i < axes.Length; i++)
                        if (rows.Number(i + 1) is long at && range.Contains(at)) yield return (axes[i], at, address);
                }
            }
        }
    }

    internal static void ReadEvents(string source, IReadOnlyList<FactStream> streams, QueryRange range,
        EventSink events, Func<string, bool>? include = null)
    {
        foreach (var stream in streams)
        foreach (var path in stream.Paths)
        {
            using var db = SegmentDb.Open(path);
            using var cmd = db.CreateCommand();
            cmd.Parameters.AddWithValue("$from", range.From);
            cmd.Parameters.AddWithValue("$to", range.To);
            foreach (var table in Tables(db))
            {
                if (!events.Wants(table.Kind) || include?.Invoke(table.Kind) == false) continue;
                var names = SegmentDb.Columns(db, table.Kind)
                    .Where(p => p.Key is not ("seq" or "at" or "op" or "unknown") &&
                        !p.Value.Type.Equals("BLOB", StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.Key).ToArray();
                // _fields is indexed by name. Resolve business time in physical column order instead.
                var times = table.Fields.Length == 1 ? ["at"] : names.Where(table.Fields.Contains).ToArray();
                var columns = times.Select(SegmentDb.Identifier).ToArray();
                var filter = string.Join(" OR ", columns.Select(c => $"({c} >= $from AND {c} < $to)"));
                cmd.CommandText = $"SELECT seq,at,{string.Join(',', names.Select(SegmentDb.Identifier))} {table.From} AND ({filter})";
                using var rows = cmd.ExecuteReader();
                var indices = times.Select(rows.GetOrdinal).ToArray();
                while (rows.Read())
                {
                    var at = indices.Where(i => !rows.IsDBNull(i)).Select(rows.GetInt64).First(range.Contains);
                    var data = new JsonObject();
                    var summary = new List<string>();
                    for (var i = 0; i < names.Length; i++)
                    {
                        var value = rows.GetValue(i + 2);
                        if (value is string { Length: > 0 } text) summary.Add(text);
                        if (value is byte[]) continue;
                        data[names[i]] = value switch
                        {
                            string str => str,
                            long n => n,
                            double n => n,
                            DBNull => null,
                            _ => throw new InvalidDataException($"未知的 SQLite 列类型：{names[i]}")
                        };
                    }
                    events.Add(source, table.Kind, at, string.Join(" · ", summary),
                        new(rows.GetInt64(1), new(source, stream.Id, rows.GetInt64(0))), data);
                }
            }
        }
    }

    internal static SourceInventory Inventory(string source, IReadOnlyList<FactStream> streams)
    {
        var kinds = new SortedDictionary<string, KindInventory>(StringComparer.Ordinal);
        foreach (var path in streams.SelectMany(s => s.Paths))
        {
            using var db = SegmentDb.Open(path);
            using var cmd = db.CreateCommand();
            foreach (var table in Tables(db))
            {
                if (!kinds.TryGetValue(table.Kind, out var kind)) kinds.Add(table.Kind, kind = new(table.Kind));
                var bounds = table.Fields.Select(SegmentDb.Identifier).Select(f => $"min({f}),max({f})");
                cmd.CommandText = $"SELECT count(*),{string.Join(',', bounds)} {table.From}";
                using var row = cmd.ExecuteReader();
                row.Read();
                kind.Rows += row.GetInt64(0);
                for (var i = 0; i < table.Fields.Length; i++)
                {
                    if (row.Number(i * 2 + 1) is not long min) continue;
                    var max = row.GetInt64(i * 2 + 2);
                    var field = table.Fields[i];
                    if (kind.Times.TryGetValue(field, out var prior))
                        (min, max) = (Math.Min(min, prior.Min), Math.Max(max, prior.Max));
                    kind.Times[field] = (min, max);
                }
            }
        }
        return new(source, streams.Count, streams.Sum(s => s.Paths.Length),
            streams.SelectMany(s => s.Missing.Select(m => $"{s.Id}/{m}")).ToArray(), kinds.Values);
    }
}
