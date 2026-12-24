using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;
using SQLitePCL;

namespace Orisumi.Query;

// The order says which declaration is newer: by month, then by when the segment was opened.
internal sealed record RawSegment(FactDevice Device, FactStream Stream, string Path, SegmentFileName File, long CreatedAt)
{
    internal string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
}

// A table as the segments declare it. Nothing here knows a particular source.
internal sealed record RawTable(string Source, string Name)
{
    internal static readonly string[] Shared = ["channel", "_coverage", "_runs", "_progress"];
    internal bool IsShared => Shared.Contains(Name);
    // _progress is a mutable cursor table without a time or an address.
    internal string? Time => Name switch { "_coverage" => "start_at", "_runs" => "started_at", "_progress" => null, _ => "at" };
    internal bool HasRef => Name is not ("_runs" or "_progress");
    internal string Unit(string field, Dictionary<string, string> units) => field == Time ? "utc_ms" : units.GetValueOrDefault(field, "");

    internal static (RawTable Table, RawSegment[] Segments) Find(Store store, string name, string? device)
    {
        if (name.Split('.') is not [var source, var table])
            throw new ArgumentException($"表名写成 <来源>.<表>，例如 macos.window：{name}");
        var segments = Segments(store, source).ToArray();
        var result = new RawTable(source, table);
        if (!segments.Any(s => { using var db = SegmentDb.Open(s.Path); return result.In(db); }))
            throw new ArgumentException($"没有这张表：{name}");
        if (device == null) return (result, segments);
        var selected = segments.Where(s => s.Device.Key == device).ToArray();
        return selected.Length > 0 ? (result, selected) : throw new ArgumentException($"这个来源没有这台设备的数据：{device}");
    }

    internal static IEnumerable<RawSegment> Segments(Store store, string? source = null) =>
        from device in FactDevice.Read(store, source == null ? null : [source])
        from entry in device.Sources
        from stream in entry.Value
        from path in stream.Paths
        select new RawSegment(device, stream, path, SegmentFileName.Parse(Path.GetFileName(path))!.Value, Created(path));

    private static long Created(string path)
    {
        using var db = SegmentDb.Open(path);
        using var cmd = db.CreateCommand();
        return (long)cmd.Scalar("SELECT created_at FROM _segment")!;
    }

    internal bool In(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        return IsShared || cmd.Scalar("SELECT 1 FROM _kinds WHERE name=$p0", Name) != null;
    }

    internal static Dictionary<string, string> Units(SqliteConnection db, string table)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT name,unit FROM _fields WHERE kind=$p0";
        cmd.Parameters.AddWithValue("$p0", table);
        using var rows = cmd.ExecuteReader();
        var units = new Dictionary<string, string>();
        while (rows.Read()) units[rows.GetString(0)] = rows.GetString(1);
        return units;
    }

    // unknown and cleared hold comma-separated names, and a table has few distinct lists.
    internal static Dictionary<string, long> Listed(SqliteConnection db, string from, string column, object?[]? values = null)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT {column},count(*) {from} GROUP BY 1";
        for (var i = 0; i < (values?.Length ?? 0); i++) cmd.Parameters.AddWithValue($"$p{i}", values![i]);
        using var rows = cmd.ExecuteReader();
        var counts = new Dictionary<string, long>();
        while (rows.Read())
            foreach (var name in SegmentDb.Names(rows.Text(0)))
                counts[name] = counts.GetValueOrDefault(name) + rows.GetInt64(1);
        return counts;
    }
}

// Conditions on stored columns, interpreted against each segment's declaration.
internal sealed class RawFilter
{
    private static readonly string[] States = ["value", "null", "unknown", "cleared"];
    private readonly List<(string Field, char Op, string Value)> conditions = [];
    private readonly QueryRange range;

    internal RawFilter(string[] where, QueryRange range)
    {
        this.range = range;
        foreach (var text in where)
        {
            var at = text.IndexOfAny(['=', '~', ':']);
            if (at <= 0) throw new ArgumentException($"--where 写成 字段=值、字段~子串、字段:状态、字段:A..B 或 字段:length:A..B：{text}");
            var (field, op, value) = (text[..at], text[at], text[(at + 1)..]);
            SegmentDb.Identifier(field);
            if (op == ':' && !States.Contains(value) && !value.Contains("..", StringComparison.Ordinal))
                throw new ArgumentException($"--where 的状态只有 {string.Join("、", States)}，范围写成 字段:A..B 或 字段:length:A..B：{text}");
            conditions.Add((field, op, value));
        }
    }

    // A segment may predate a field, but a field no segment has is a typo.
    internal void Require(RawTable table, RawSegment[] segments)
    {
        if (table.Time == null && range is not { From: long.MinValue, To: long.MaxValue })
            throw new ArgumentException($"{table.Name} 没有时间列，不能用 --from、--to。");
        var missing = conditions.Select(c => c.Field).ToHashSet();
        foreach (var segment in segments)
        {
            if (missing.Count == 0) return;
            using var db = SegmentDb.Open(segment.Path);
            missing.ExceptWith(SegmentDb.Columns(db, table.Name).Keys);
        }
        if (missing.Count > 0) throw new ArgumentException($"没有这个字段：{string.Join("、", missing)}");
    }

    // A FROM clause with its positional values; null when the segment cannot hold a matching row.
    // A row written before a field existed neither has the field nor left it out, so it matches no condition on it.
    internal (string From, object?[] Values)? In(SqliteConnection db, RawTable table)
    {
        if (!table.In(db)) return null;
        var columns = SegmentDb.Columns(db, table.Name);
        // A disappearance row says nothing about declared fields, but its own columns are as written.
        var declared = RawTable.Units(db, table.Name);
        var tests = new List<string> { "1" };
        var values = new List<object?>();
        if (table.Time is { } time && (range.From != long.MinValue || range.To != long.MaxValue))
        {
            tests.Add($"{time} >= {Bind(range.From)} AND {time} < {Bind(range.To)}");
        }
        foreach (var (field, op, value) in conditions)
        {
            var listed = (string list) => columns.ContainsKey(list) ? $"instr(','||coalesce({list},'')||',',{Bind($",{field},")})>0" : "0";
            if (!columns.TryGetValue(field, out var info)) return null;
            var column = SegmentDb.Identifier(field);
            tests.Add((op, value) switch
            {
                ('=', _) => $"{column} = {Bind(value)}",
                ('~', _) => $"instr(lower({column}),lower({Bind(value)}))>0",
                (_, "value") => $"{column} IS NOT NULL AND {column} <> ''",
                (_, "null") => $"{column} IS NULL AND NOT {listed("unknown")} AND NOT {listed("cleared")}" +
                    (columns.ContainsKey("op") && declared.ContainsKey(field) ? " AND op<>'gone'" : ""),
                (_, "unknown" or "cleared") => listed(value),
                _ => Interval(field, column, info.Type, value)
            });
        }
        return ($"FROM {SegmentDb.Identifier(table.Name)} WHERE {string.Join(" AND ", tests)}", [.. values]);

        string Bind(object? value)
        {
            values.Add(value);
            return "$p" + (values.Count - 1).ToString(CultureInfo.InvariantCulture);
        }

        string Interval(string field, string column, string type, string value)
        {
            var length = value.StartsWith("length:", StringComparison.Ordinal);
            var ends = (length ? value["length:".Length..] : value).Split("..", 2);
            var (a, b) = (ends[0], ends[1]);
            if (a == "" && b == "") throw new ArgumentException($"--where {field}:{value} 至少要写一个端点，写成 A.. 或 ..B。");
            if (length)
                column = type switch
                {
                    "TEXT" => TextLength(db, column),
                    "BLOB" => $"length({column})",
                    _ => throw new ArgumentException($"--where 数值字段 {field} 不能用 length，范围写成 {field}:A..B。")
                };
            else if (type is "TEXT" or "BLOB")
                throw new ArgumentException($"--where {field} 的长度范围写成 {field}:length:A..B。");
            else if (table.Unit(field, declared) == "utc_ms")
            {
                var (from, to) = QueryRange.Bounds(a == "" ? null : a, b == "" ? null : b, range.Zone, field: field);
                if (from == null) return $"{column} < {Bind(to)}";
                if (to == null) return $"{column} >= {Bind(from)}";
                return $"{column} >= {Bind(from)} AND {column} < {Bind(to)}";
            }

            if (a == "") return $"{column} <= {Bind(Number(b))}";
            if (b == "") return $"{column} >= {Bind(Number(a))}";
            var (low, high) = (Number(a), Number(b));
            // Let SQLite compare mixed INTEGER and REAL bounds without rounding a large integer.
            using var cmd = db.CreateCommand();
            if (cmd.Scalar("SELECT $p0 > $p1", low, high) is 1L)
                throw new ArgumentException($"--where {field}:{value} 的 A 不能大于 B。");
            return $"{column} BETWEEN {Bind(low)} AND {Bind(high)}";

            object Number(string text)
            {
                if (long.TryParse(text, CultureInfo.InvariantCulture, out var integer)) return integer;
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real)) return real;
                throw new ArgumentException($"--where {field}:{value} 的端点需要数字：{text}");
            }
        }
    }

    private static string TextLength(SqliteConnection db, string column)
    {
        // SQLite length(TEXT) stops at NUL and counts code points. Count UTF-16 units directly on the row's UTF-8 bytes.
        var rc = raw.sqlite3_create_function(db.Handle, "utf16_length", 1, raw.SQLITE_DETERMINISTIC, null, static (context, _, args) =>
        {
            if (raw.sqlite3_value_type(args[0]) == raw.SQLITE_NULL) raw.sqlite3_result_null(context);
            else raw.sqlite3_result_int(context, Encoding.UTF8.GetCharCount(raw.sqlite3_value_blob(args[0])));
        });
        SqliteException.ThrowExceptionForRC(rc, db.Handle);
        return $"utf16_length({column})";
    }
}
