using System.CommandLine;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Cli;

// Reads stored tables through each segment's own description, without interpreting any source.
internal static class RawCommand
{
    private const int TextLimit = 400;

    internal static Command Create(Option<string?> store, TextWriter output) =>
        new("raw", "按分段的自描述读取原始表，不解读来源。")
        {
            Tables(store, output), Values(store, output), Rows(store, output), State(store, output)
        };

    private static Store Location(ParseResult result, Option<string?> store) => new(result.GetValue(store) ?? Instance.DefaultRoot());
    private static Argument<string> TableArgument() => new("table") { Description = "<来源>.<表>，例如 macos.window。" };
    private static Option<string[]> WhereOption() => new("--where")
        { Description = "条件可重复，同时成立。字段=值、字段~子串、字段:value|null|unknown|cleared、字段:A..B、字段:length:A..B。" +
            "范围可省一端。数值、文本长度（UTF-16）和 BLOB 字节数含两端。utc_ms 同 --from、--to，含结束日期，不含结束时刻。" };

    private static Option<string?> DeviceOption() => new("--device") { Description = "只读一台设备，用设备键，默认全部。" };

    // Map items in parallel and keep their order. PLINQ's ordered operators fail under NativeAOT.
    private static List<TResult> Gather<TSource, TResult>(IEnumerable<TSource> source, Func<TSource, IEnumerable<TResult>> map)
    {
        var items = source.ToArray();
        var parts = new List<TResult>[items.Length];
        RunParallel(items.Length, i => parts[i] = map(items[i]).ToList());
        return [.. parts.SelectMany(part => part)];
    }

    // A --where type error is only known when the worker opens its segment.
    private static void RunParallel(int count, Action<int> action)
    {
        try { Parallel.For(0, count, action); }
        catch (AggregateException error) when (error.InnerExceptions.All(e => e is ArgumentException))
        {
            throw error.InnerExceptions[0];
        }
    }

    private static Command Tables(Option<string?> store, TextWriter output)
    {
        var command = new Command("tables", "列出每张表的声明，以及各分段里每个字段的填写数，输出 JSON Lines。");
        command.SetAction(result =>
        {
            var tables = new SortedDictionary<string, List<TablePart>>(StringComparer.Ordinal);
            foreach (var part in Gather(RawTable.Segments(Location(result, store)), Parts))
            {
                var name = $"{part.Table.Source}.{part.Table.Name}";
                if (!tables.TryGetValue(name, out var list)) tables.Add(name, list = []);
                list.Add(part);
            }
            foreach (var (name, parts) in tables) JsonLine.Write(output, json => WriteTable(json, name, parts));
        });
        return command;
    }

    private sealed record Field(string Name, string Type, bool Declared, string Unit, string Channel, string Together, string Empty, string Description);
    private sealed record TablePart(RawTable Table, RawSegment Segment, string[] Declaration, Field[] Fields, long Rows, long? First, long? Last,
        Dictionary<string, long> Ops, Dictionary<string, (long Filled, long Empty, long Unknown, long Cleared)> Counts);

    private static IEnumerable<TablePart> Parts(RawSegment segment)
    {
        using var db = SegmentDb.Open(segment.Path);
        using var cmd = db.CreateCommand();
        // One snapshot: the collector may commit to a live segment between these queries.
        cmd.Execute("BEGIN");
        cmd.CommandText = "SELECT source FROM _segment";
        var source = (string)cmd.ExecuteScalar()!;
        var kinds = SegmentSchema.Read(db, "facts", source).Kinds.ToDictionary(k => k.Name);
        foreach (var name in kinds.Keys.Concat(RawTable.Shared))
        {
            var table = new RawTable(source, name);
            var kind = kinds.GetValueOrDefault(name);
            string[] declaration = kind == null
                ? [name, "shared", "", "", SegmentDescriptions.Tables[name], ""]
                : [name, kind.ShapeText, kind.Mode, kind.KeyMeaning, kind.Description, kind.Limitations];
            var fields = SegmentDb.Columns(db, name).Select(c =>
            {
                var f = kind?.Fields.FirstOrDefault(f => f.Name == c.Key);
                return f == null
                    ? new Field(c.Key, c.Value.Type, false, "", "", "", "", SegmentDescriptions.Column(name, c.Key))
                    : new Field(f.Name, f.SqlType, true, f.Unit, f.Channel, f.Together, f.EmptyMeaning, f.Description);
            }).ToArray();
            var from = $"FROM {SegmentDb.Identifier(table.Name)}";
            var ops = new Dictionary<string, long>();
            cmd.Parameters.Clear();
            if (fields.Any(f => f.Name == "op"))
            {
                cmd.CommandText = $"SELECT op,count(*) {from} GROUP BY 1";
                using var rows = cmd.ExecuteReader();
                while (rows.Read()) ops[rows.GetString(0)] = rows.GetInt64(1);
            }
            var unknown = fields.Any(f => f.Name == "unknown") ? RawTable.Listed(db, from, "unknown") : [];
            var cleared = fields.Any(f => f.Name == "cleared") ? RawTable.Listed(db, from, "cleared") : [];
            var time = table.Time is { } column ? $"min({column}),max({column})" : "NULL,NULL";
            cmd.CommandText = $"SELECT count(*),{time}," + string.Join(',', fields.Select(f => SegmentDb.Identifier(f.Name))
                .Select(f => $"count({f}),total({f}='')")) + " " + from;
            using var row = cmd.ExecuteReader();
            row.Read();
            yield return new(table, segment, declaration, fields, row.GetInt64(0), row.Number(1), row.Number(2), ops,
                fields.Select((f, i) => (f.Name, Counts: (row.GetInt64(3 + i * 2), (long)row.GetDouble(4 + i * 2),
                    unknown.GetValueOrDefault(f.Name), cleared.GetValueOrDefault(f.Name)))).ToDictionary(f => f.Name, f => f.Counts));
        }
    }

    private static void WriteTable(Utf8JsonWriter json, string name, List<TablePart> parts)
    {
        // The newest declaration speaks for the table. A field only older segments have keeps its own.
        var newest = parts.OrderBy(p => p.Segment.File.Month).ThenBy(p => p.Segment.CreatedAt).Reverse().ToArray();
        var table = newest[0].Table;
        json.WriteString("table", name);
        foreach (var (key, value) in new[] { "shape", "mode", "key_meaning", "description", "limitations" }.Zip(newest[0].Declaration.Skip(1)))
            json.WriteString(key, value);
        json.WriteBoolean("has_reader", SourceReaders.Interprets(table.Source, table.Name));
        json.WriteStartArray("fields");
        foreach (var field in newest.SelectMany(p => p.Fields).DistinctBy(f => f.Name))
        {
            json.WriteStartObject();
            json.WriteString("name", field.Name);
            json.WriteString("type", field.Type);
            json.WriteBoolean("declared", field.Declared);
            json.WriteString("unit", field.Unit);
            json.WriteString("channel", field.Channel);
            json.WriteString("together", field.Together);
            json.WriteString("empty_meaning", field.Empty);
            json.WriteString("description", field.Description);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteStartArray("parts");
        foreach (var part in parts)
        {
            json.WriteStartObject();
            json.WriteString("device", part.Segment.Device.Key);
            json.WriteString("device_name", part.Segment.Device.Name);
            json.WriteString("stream", part.Segment.Stream.Id);
            json.WriteString("segment", part.Segment.Name);
            json.WriteString("month", part.Segment.File.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture));
            json.WriteNumber("rows", part.Rows);
            if (part.First is { } first) json.WriteNumber("first", first);
            if (part.Last is { } last) json.WriteNumber("last", last);
            json.WriteStartObject("ops");
            foreach (var (op, count) in part.Ops) json.WriteNumber(op, count);
            json.WriteEndObject();
            // [filled, of which '', unknown, cleared]; a field missing here does not exist in the segment.
            json.WriteStartObject("fields");
            if (part.Rows > 0)
                foreach (var (field, counts) in part.Counts)
                {
                    json.WriteStartArray(field);
                    json.WriteNumberValue(counts.Filled);
                    json.WriteNumberValue(counts.Empty);
                    json.WriteNumberValue(counts.Unknown);
                    json.WriteNumberValue(counts.Cleared);
                    json.WriteEndArray();
                }
            json.WriteEndObject();
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    private static Command Values(Option<string?> store, TextWriter output)
    {
        var (table, device, where, from, to, zone) = (TableArgument(), DeviceOption(), WhereOption(), QueryRange.FromOption(), QueryRange.ToOption(), QueryRange.ZoneOption());
        var only = new Option<string[]>("--field") { Description = "只统计指定字段，可重复，默认全部。" };
        var limit = new Option<int>("--limit") { Description = "每个字段最多列出几个值。", DefaultValueFactory = _ => 20 };
        (from.Description, to.Description) = ("按观测时间截取，默认不限。", "按观测时间截取，默认不限。");
        var command = new Command("values", "统计一张表每个字段的取值与分布，输出 JSON Lines。") { table, device, only, where, from, to, zone, limit };
        command.SetAction(result =>
        {
            var range = QueryRange.Parse(result.GetValue(from), result.GetValue(to), result.GetValue(zone), defaultToToday: false);
            var filter = new RawFilter(result.GetValue(where) ?? [], range);
            var (source, segments) = RawTable.Find(Location(result, store), result.GetRequiredValue(table), result.GetValue(device));
            filter.Require(source, segments);
            var fields = new Dictionary<string, (string Type, string Unit)>();
            foreach (var segment in segments.OrderBy(s => s.File.Month).ThenBy(s => s.CreatedAt))
            {
                using var db = SegmentDb.Open(segment.Path);
                if (!source.In(db)) continue;
                var units = RawTable.Units(db, source.Name);
                foreach (var (name, column) in SegmentDb.Columns(db, source.Name)) fields[name] = (column.Type, source.Unit(name, units));
            }
            if (result.GetValue(only) is { Length: > 0 } names)
            {
                if (names.FirstOrDefault(n => !fields.ContainsKey(n)) is { } missing) throw new ArgumentException($"没有这个字段：{missing}");
                fields = fields.Where(f => names.Contains(f.Key)).ToDictionary();
            }
            var counts = fields.Select(f => new ValueCount(f.Key, f.Value.Unit, f.Value.Type == "BLOB")).ToArray();
            RunParallel(segments.Length, i => Count(source, segments[i], filter, counts));
            foreach (var count in counts)
                JsonLine.Write(output, json => WriteValues(json, count, range, result.GetValue(limit)));
        });
        return command;
    }

    private sealed class ValueCount(string name, string unit, bool blob)
    {
        internal string Field => name;
        internal string Unit => unit;
        internal bool Blob => blob;
        internal long Rows, Gone, Unknown, Cleared;
        // A BLOB is counted by its size.
        internal Dictionary<object, long> Values { get; } = [];
        // How long after a source's own time the row was observed.
        internal Dictionary<long, long> Lags { get; } = [];
        // Rows per top-level key of the column's JSON objects.
        internal long Objects;
        internal Dictionary<string, long> Keys { get; } = [];
    }

    // Distinct long texts are told apart by hash, so counting a column of transcripts does not hold them all.
    private sealed record LongText(string Head, int Length, UInt128 Hash)
    {
        internal static object Of(object value) => value is string { Length: > TextLimit } text
            ? new LongText(Cut(text), text.Length, BitConverter.ToUInt128(SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan())))) : value;

        // Never split a surrogate pair.
        internal static string Cut(string text) => text[..(char.IsHighSurrogate(text[TextLimit - 1]) ? TextLimit - 1 : TextLimit)];
    }

    private static void Count(RawTable table, RawSegment segment, RawFilter filter, ValueCount[] counts)
    {
        using var db = SegmentDb.Open(segment.Path);
        using var cmd = db.CreateCommand();
        // One snapshot, so every field counts the same rows of a live segment.
        cmd.Execute("BEGIN");
        if (filter.In(db, table) is not var (from, values)) return;
        var columns = SegmentDb.Columns(db, table.Name);
        var total = (long)cmd.Scalar($"SELECT count(*) {from}", values)!;
        var gone = columns.ContainsKey("op") ? (long)cmd.Scalar($"SELECT count(*) {from} AND op='gone'", values)! : 0;
        var unknown = columns.ContainsKey("unknown") ? RawTable.Listed(db, from, "unknown", values) : [];
        var cleared = columns.ContainsKey("cleared") ? RawTable.Listed(db, from, "cleared", values) : [];
        foreach (var count in counts.Where(c => columns.ContainsKey(c.Field)))
        {
            var column = SegmentDb.Identifier(count.Field);
            var found = Read($"SELECT {(count.Blob ? $"length({column})" : column)},count(*) {from} AND {column} IS NOT NULL GROUP BY 1",
                count.Blob ? value => (value, null) : value => (LongText.Of(value), JsonKeys(value)));
            var lags = count.Unit == "utc_ms" && !table.IsShared && count.Field != table.Time
                ? Read($"SELECT at-{column},count(*) {from} AND {column} IS NOT NULL GROUP BY 1", value => (value, null)) : [];
            lock (count)
            {
                count.Rows += total;
                count.Gone += gone;
                count.Unknown += unknown.GetValueOrDefault(count.Field);
                count.Cleared += cleared.GetValueOrDefault(count.Field);
                foreach (var (value, keys, rows) in found)
                {
                    count.Values[value] = count.Values.GetValueOrDefault(value) + rows;
                    if (keys == null) continue;
                    count.Objects += rows;
                    foreach (var key in keys) count.Keys[key] = count.Keys.GetValueOrDefault(key) + rows;
                }
                foreach (var (lag, _, rows) in lags) count.Lags[(long)lag] = count.Lags.GetValueOrDefault((long)lag) + rows;
            }
        }

        List<(object Value, HashSet<string>? Keys, long Rows)> Read(string sql, Func<object, (object, HashSet<string>?)> convert)
        {
            cmd.CommandText = sql;
            using var rows = cmd.ExecuteReader();
            var list = new List<(object, HashSet<string>?, long)>();
            while (rows.Read())
            {
                var (value, keys) = convert(rows.GetValue(0));
                list.Add((value, keys, rows.GetInt64(1)));
            }
            return list;
        }
    }

    private static HashSet<string>? JsonKeys(object value)
    {
        if (value is not string { Length: > 1 } text || text[0] != '{') return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
        }
        catch (JsonException) { return null; }
    }

    private static void WriteValues(Utf8JsonWriter json, ValueCount count, QueryRange range, int limit)
    {
        var filled = count.Values.Values.Sum();
        json.WriteString("field", count.Field);
        json.WriteNumber("rows", count.Rows);
        json.WriteNumber("gone", count.Gone);
        json.WriteNumber("filled", filled);
        json.WriteNumber("empty", count.Values.GetValueOrDefault(""));
        json.WriteNumber("unknown", count.Unknown);
        json.WriteNumber("cleared", count.Cleared);
        if (!count.Blob)
        {
            json.WriteNumber("distinct", count.Values.Count);
            json.WriteStartArray("top");
            foreach (var (value, n) in count.Values.OrderByDescending(v => v.Value).ThenBy(v => v.Key is LongText text ? text.Head : Convert.ToString(v.Key, CultureInfo.InvariantCulture), StringComparer.Ordinal).Take(limit))
            {
                json.WriteStartObject();
                json.WritePropertyName("value");
                var cut = WriteValue(json, value);
                if (cut != null) json.WriteNumber("length", cut.Value);
                json.WriteNumber("count", n);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        if (count.Objects > 0)
        {
            json.WriteNumber("objects", count.Objects);
            json.WriteStartObject("keys");
            // An object keyed by path or ID has no schema to show; keep the most common keys.
            foreach (var (key, n) in count.Keys.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal).Take(limit))
                json.WriteNumber(key, n);
            json.WriteEndObject();
        }
        if (count.Unit == "utc_ms")
        {
            json.WriteStartObject("days");
            foreach (var day in count.Values.Where(v => v.Key is long).Select(v => (At: (long)v.Key, v.Value)).Where(v => IsDate(v.At))
                .GroupBy(v => Date(v.At)).OrderBy(g => g.Key, StringComparer.Ordinal))
                json.WriteNumber(day.Key, day.Sum(v => v.Value));
            json.WriteEndObject();
        }
        if (count.Values.Keys.Any(v => v is double))
            Percentiles("percentiles", count.Values.Where(v => v.Key is long or double)
                .Select(v => (Convert.ToDouble(v.Key, CultureInfo.InvariantCulture), v.Value)).ToArray());
        else
            Percentiles(count.Blob ? "sizes" : "percentiles", count.Values.Where(v => v.Key is long).Select(v => ((long)v.Key, v.Value)).ToArray());
        if (count.Lags.Count > 0) Percentiles("lag_ms", count.Lags.Select(v => (v.Key, v.Value)).ToArray());
        var lengths = count.Values.Select(v => (Length: v.Key is LongText text ? text.Length : (v.Key as string)?.Length ?? 0, v.Value))
            .Where(v => v.Length > 0).Select(v => ((long)v.Length, v.Value)).ToArray();
        Percentiles("lengths", lengths);

        string Date(long at) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(at), range.Zone)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // The minimum, then the value below which 1%, 2% … 100% of the rows fall.
        void Percentiles<T>(string name, (T Value, long Count)[] values) where T : struct
        {
            if (values.Length == 0) return;
            Array.Sort(values);
            var total = values.Sum(v => v.Count);
            json.WriteStartArray(name);
            var (index, seen) = (0, values[0].Count);
            for (var p = 0; p <= 100; p++)
            {
                while (seen * 100 < total * p) seen += values[++index].Count;
                WriteValue(json, values[index].Value);
            }
            json.WriteEndArray();
        }
    }

    private static bool IsDate(long at) => at >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() + 86_400_000 &&
        at <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() - 86_400_000;

    // Returns the full length when a text value was cut; `show` prints it whole.
    private static int? WriteValue(Utf8JsonWriter json, object value)
    {
        switch (LongText.Of(value))
        {
            case LongText text:
                json.WriteStringValue(text.Head);
                return text.Length;
            case string text: json.WriteStringValue(text); break;
            case long n: json.WriteNumberValue(n); break;
            case double n: json.WriteNumberValue(n); break;
            case byte[] blob:
                json.WriteStartObject();
                json.WriteNumber("bytes", blob.Length);
                json.WriteEndObject();
                break;
            default: throw new InvalidDataException($"未知的 SQLite 列类型：{value.GetType()}");
        }
        return null;
    }

    private static Command Rows(Option<string?> store, TextWriter output)
    {
        var (table, device, where, from, to, zone) = (TableArgument(), DeviceOption(), WhereOption(), QueryRange.FromOption(), QueryRange.ToOption(), QueryRange.ZoneOption());
        var limit = new Option<int>("--limit") { Description = "最多列出几行。", DefaultValueFactory = _ => 100 };
        var after = new Option<string?>("--after") { Description = "从上一页最后一行的 cursor 之后继续。" };
        (from.Description, to.Description) = ("按观测时间截取，默认不限。", "按观测时间截取，默认不限。");
        var command = new Command("rows", "按观测时间从新到旧列出原始行，输出 JSON Lines。") { table, device, where, from, to, zone, limit, after };
        command.SetAction(result =>
        {
            var filter = new RawFilter(result.GetValue(where) ?? [],
                QueryRange.Parse(result.GetValue(from), result.GetValue(to), result.GetValue(zone), defaultToToday: false));
            var (source, segments) = RawTable.Find(Location(result, store), result.GetRequiredValue(table), result.GetValue(device));
            filter.Require(source, segments);
            var take = result.GetValue(limit);
            var start = result.GetValue(after) is { } text ? RawCursor.Parse(text) : (RawCursor?)null;
            var time = source.Time ?? "0";
            // Addresses first: a page holds few rows, and most columns of the rest never need reading.
            var page = Gather(segments, segment =>
            {
                var found = new List<(RawCursor Cursor, RawSegment Segment)>();
                using var db = SegmentDb.Open(segment.Path);
                if (filter.In(db, source) is not var (clause, values)) return found;
                using var cmd = db.CreateCommand();
                // Rows with the start's own time still compare by stream, segment and rowid below.
                var bound = start is { } s ? $" AND {time} <= {s.Time.ToString(CultureInfo.InvariantCulture)}" : "";
                cmd.CommandText = $"SELECT {time},rowid {clause}{bound} ORDER BY 1 DESC,2 DESC";
                for (var i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue($"$p{i}", values[i]);
                using var rows = cmd.ExecuteReader();
                while (found.Count < take && rows.Read())
                {
                    var cursor = new RawCursor(rows.GetInt64(0), segment.Stream.Id, segment.File.SegmentNo, rows.GetInt64(1));
                    if (start is not { } last || cursor.CompareTo(last) < 0) found.Add((cursor, segment));
                }
                return found;
            }).OrderByDescending(r => r.Cursor).Take(take).ToArray();
            foreach (var chunk in page.Chunk(200))
            {
                var open = new Dictionary<string, SqliteConnection>();
                try
                {
                    foreach (var (cursor, segment) in chunk)
                    {
                        if (!open.TryGetValue(segment.Path, out var db)) open.Add(segment.Path, db = SegmentDb.Open(segment.Path));
                        JsonLine.Write(output, json => WriteRow(json, db, source, segment, cursor));
                    }
                }
                finally { foreach (var db in open.Values) db.Dispose(); }
            }
        });
        return command;
    }

    private readonly record struct RawCursor(long Time, string Stream, long Segment, long Row) : IComparable<RawCursor>
    {
        public int CompareTo(RawCursor other)
        {
            var order = Time.CompareTo(other.Time);
            if (order == 0) order = string.CompareOrdinal(Stream, other.Stream);
            if (order == 0) order = Segment.CompareTo(other.Segment);
            return order == 0 ? Row.CompareTo(other.Row) : order;
        }

        internal static RawCursor Parse(string text) =>
            text.Split('/') is [var time, var stream, var segment, var row] && Store.IsStreamId(stream) &&
            long.TryParse(time, CultureInfo.InvariantCulture, out var at) && long.TryParse(segment, CultureInfo.InvariantCulture, out var number) &&
            long.TryParse(row, CultureInfo.InvariantCulture, out var id) ? new(at, stream, number, id)
                : throw new ArgumentException($"--after 需要 raw rows 输出的 cursor：{text}");

        public override string ToString() => FormattableString.Invariant($"{Time}/{Stream}/{Segment}/{Row}");
    }

    private static void WriteRow(Utf8JsonWriter json, SqliteConnection db, RawTable table, RawSegment segment, RawCursor cursor)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {SegmentDb.Identifier(table.Name)} WHERE rowid=$p0";
        cmd.Parameters.AddWithValue("$p0", cursor.Row);
        using var row = cmd.ExecuteReader();
        row.Read();
        json.WriteString("cursor", cursor.ToString());
        if (table.HasRef) json.WriteString("ref", new FactRef(table.Source, cursor.Stream, cursor.Row).ToString());
        json.WriteString("device", segment.Device.Key);
        json.WriteString("segment", segment.Name);
        var cut = new List<(string Name, int Length)>();
        json.WriteStartObject("row");
        for (var i = 0; i < row.FieldCount; i++)
        {
            if (row.IsDBNull(i)) continue;
            json.WritePropertyName(row.GetName(i));
            // A key addresses its object and the lists name fields, so a reader needs them whole.
            if (row.GetName(i) is "key" or "unknown" or "cleared") json.WriteStringValue(row.GetString(i));
            else if (WriteValue(json, row.GetValue(i)) is { } length) cut.Add((row.GetName(i), length));
        }
        json.WriteEndObject();
        if (cut.Count == 0) return;
        json.WriteStartObject("cut");
        foreach (var (name, length) in cut) json.WriteNumber(name, length);
        json.WriteEndObject();
    }

    private static readonly object Unknown = new();

    private static Command State(Option<string?> store, TextWriter output)
    {
        var (table, device, from, to, zone) = (TableArgument(), DeviceOption(), QueryRange.FromOption(), QueryRange.ToOption(), QueryRange.ZoneOption());
        var key = new Option<string?>("--key") { Description = "只折叠一个对象，默认这段时间里的全部对象。" };
        var command = new Command("state", "把状态表的稀疏行折叠成每个字段的取值区间，输出 JSON Lines。") { table, device, key, from, to, zone };
        command.SetAction(result =>
        {
            var range = QueryRange.Parse(result.GetValue(from), result.GetValue(to), result.GetValue(zone));
            var (source, segments) = RawTable.Find(Location(result, store), result.GetRequiredValue(table), result.GetValue(device));
            if (!segments.Any(s =>
            {
                using var db = SegmentDb.Open(s.Path);
                using var cmd = db.CreateCommand();
                return cmd.Scalar("SELECT 1 FROM _kinds WHERE name=$p0 AND shape='state'", source.Name) != null;
            })) throw new ArgumentException($"只有状态表能折叠：{source.Source}.{source.Name}");
            var only = result.GetValue(key);
            foreach (var group in segments.GroupBy(s => s.Stream))
            {
                var paths = group.Key.RunSegments(range);
                if (paths.Count == 0) continue;
                var fields = new List<string>();
                foreach (var path in paths)
                {
                    using var db = SegmentDb.Open(path);
                    fields.AddRange(RawTable.Units(db, source.Name).Keys.Except(fields));
                }
                var context = SegmentFolder.LoadStreamContext(paths, range.From, range.To);
                var spans = Gather(fields, field => SegmentFolder.FoldField<object>(paths, context, source.Name, field,
                    range.From, range.To, (row, i) => row.GetValue(i), Unknown, only).Select(span => (Field: field, Span: span)));
                foreach (var (field, span) in spans.OrderBy(s => s.Span.Key, StringComparer.Ordinal).ThenBy(s => s.Span.Start)
                    .ThenBy(s => fields.IndexOf(s.Field)))
                    JsonLine.Write(output, json =>
                    {
                        json.WriteString("device", group.First().Device.Key);
                        json.WriteString("ref", new FactRef(source.Source, group.Key.Id, span.Seq).ToString());
                        json.WriteNumber("run", span.Run);
                        json.WriteString("key", span.Key);
                        json.WriteString("field", field);
                        json.WriteNumber("from", span.Start);
                        json.WriteNumber("to", span.End);
                        json.WriteNumber("at", span.ObservedAt);
                        if (span.IsCleared) json.WriteString("state", "cleared");
                        else if (ReferenceEquals(span.Value, Unknown)) json.WriteString("state", "unknown");
                        else
                        {
                            json.WritePropertyName("value");
                            if (WriteValue(json, span.Value) is { } length) json.WriteNumber("length", length);
                        }
                    });
            }
        });
        return command;
    }
}
