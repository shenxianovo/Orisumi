using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Query;

// Read stored fields under each segment's declaration.
public static class RawQuery
{
    private const int TextLimit = 400;

    // Map items in parallel and keep their order. PLINQ's ordered operators fail under NativeAOT.
    private static List<TResult> Gather<TSource, TResult>(IEnumerable<TSource> source, Func<TSource, IEnumerable<TResult>> map)
    {
        var items = source.ToArray();
        var parts = new List<TResult>[items.Length];
        RunParallel(items.Length, i => parts[i] = map(items[i]).ToList());
        return [.. parts.SelectMany(part => part)];
    }

    // Report the underlying segment error just as a sequential scan would.
    private static void RunParallel(int count, Action<int> action)
    {
        var options = new ParallelOptions { CancellationToken = SegmentDb.ReadCancellation.Value };
        try { Parallel.For(0, count, options, action); }
        catch (AggregateException error)
        {
            ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
        }
    }

    public static void Tables(JsonOutput output, Store store)
    {
        var tables = new SortedDictionary<string, List<TablePart>>(StringComparer.Ordinal);
        foreach (var part in Gather(RawTable.Segments(store), Parts))
        {
            var name = $"{part.Table.Source}.{part.Table.Name}";
            if (!tables.TryGetValue(name, out var list)) tables.Add(name, list = []);
            list.Add(part);
        }
        foreach (var (name, parts) in tables) output.WriteObject(json => WriteTable(json, name, parts));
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
                : [name, kind.ShapeText, kind.Mode, kind.KeyMeaning, kind.Description, kind.Limitations, kind.ObservationText, kind.IdentityScopeText];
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
        foreach (var (key, value) in new[] { "shape", "mode", "key_meaning", "description", "limitations", "observation", "identity_scope" }.Zip(newest[0].Declaration.Skip(1)))
            json.WriteString(key, value);
        json.WriteBoolean("has_reader", SourceTables.Interprets(table.Source, table.Name));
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

    public static void Values(JsonOutput output, Store store, string table, QueryRange range, string? device, string[] where, string[] only, int limit)
    {
        var filter = new RawFilter(where, range);
        var (source, segments) = RawTable.Find(store, table, device);
        filter.Require(source, segments);
        var fields = new Dictionary<string, (string Type, string Unit)>();
        foreach (var segment in segments.OrderBy(s => s.File.Month).ThenBy(s => s.CreatedAt))
        {
            using var db = SegmentDb.Open(segment.Path);
            if (!source.In(db)) continue;
            var units = RawTable.Units(db, source.Name);
            foreach (var (name, column) in SegmentDb.Columns(db, source.Name)) fields[name] = (column.Type, source.Unit(name, units));
        }
        if (only is { Length: > 0 } names)
        {
            if (names.FirstOrDefault(n => !fields.ContainsKey(n)) is { } missing) throw new ArgumentException($"没有这个字段：{missing}");
            fields = fields.Where(f => names.Contains(f.Key)).ToDictionary();
        }
        var counts = fields.Select(f => new ValueCount(f.Key, f.Value.Unit, f.Value.Type == "BLOB")).ToArray();
        RunParallel(segments.Length, i => Count(source, segments[i], filter, counts));
        foreach (var count in counts)
            output.WriteObject(json => WriteValues(json, count, range, limit));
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

    public static void Rows(JsonOutput output, Store store, string table, QueryRange range, string? device, string[] where, int limit, string? after)
    {
        var filter = new RawFilter(where, range);
        var (source, segments) = RawTable.Find(store, table, device);
        filter.Require(source, segments);
        var start = after is { } text ? RawCursor.Parse(text) : (RawCursor?)null;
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
            while (found.Count < limit && rows.Read())
            {
                var cursor = new RawCursor(rows.GetInt64(0), segment.Stream.Id, segment.File.SegmentNo, rows.GetInt64(1));
                if (start is not { } last || cursor.CompareTo(last) < 0) found.Add((cursor, segment));
            }
            return found;
        }).OrderByDescending(r => r.Cursor).Take(limit).ToArray();
        foreach (var chunk in page.Chunk(200))
        {
            var open = new Dictionary<string, SqliteConnection>();
            try
            {
                foreach (var (cursor, segment) in chunk)
                {
                    if (!open.TryGetValue(segment.Path, out var db)) open.Add(segment.Path, db = SegmentDb.Open(segment.Path));
                    output.WriteObject(json => WriteRow(json, db, source, segment, cursor));
                }
            }
            finally { foreach (var db in open.Values) db.Dispose(); }
        }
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

    public const int DefaultSampleLimit = 1000;

    public enum FieldStatus { Known, Unknown, Cleared }
    public sealed record FieldState(string Device, EntityKey Entity, string Field, FieldStatus Status, object? Value);

    // Continuous readings have bounds. Samples have no inferred duration, even within one run.
    public sealed record StateReading(FieldState Value, FactStamp Stamp, long? Start = null, long? End = null,
        long? RequestedAt = null, FieldObservation? Confirmation = null, bool LastKnown = false, int? Total = null, bool Truncated = false)
    {
        // Included when the same field has different declarations across segments.
        public FieldSpec? Declaration { get; init; }
    }

    public static IEnumerable<StateReading> ReadState(Store store, string table, QueryRange range,
        string? device = null, string? key = null, int limit = DefaultSampleLimit)
    {
        if (limit <= 0) throw new ArgumentException("--limit 需要正整数。");
        var (source, segments) = RawTable.Find(store, table, device);
        var declared = segments.GroupBy(s => s.Stream).SelectMany(g => StateParts(source, g)).ToArray();
        if (declared.Length == 0) throw new ArgumentException($"只有状态表能折叠：{source.Source}.{source.Name}");
        if (range.From >= range.To) yield break;
        var sampled = declared.Where(p => p.Kind.Observation == ObservationKind.Sampled).ToArray();
        if (sampled.Length > 0)
        {
            if (key == null)
            {
                foreach (var reading in RecentSamples(source, sampled, range, limit)) yield return reading;
            }
            else
            {
                foreach (var group in sampled.GroupBy(s => s.Segment.Stream))
                foreach (var reading in Samples(source, group, range, [key])) yield return reading;
            }
        }
        foreach (var group in declared.Where(p => p.Kind.Observation == ObservationKind.Continuous).GroupBy(p => p.Segment.Stream))
        {
            var stream = group.Key;
            var kinds = group.ToDictionary(p => p.Segment.Path, p => p.Kind);
            var paths = stream.RunSegments(range.From, range.To).Where(kinds.ContainsKey).ToList();
            if (paths.Count == 0) continue;
            var fields = paths.SelectMany(path => kinds[path].Fields).Select(f => f.Name).Distinct().ToList();
            var context = SegmentFolder.LoadStreamContext(paths, range.From, range.To);
            var spans = Gather(fields, field => SegmentFolder.FoldField<object>(paths, context, source.Name, field,
                range.From, range.To, (row, i) => row.GetValue(i), Unknown, key).Select(span => (Field: field, Span: span)));
            if (source.Source == "browser")
                spans.AddRange(BrowserQuery.SnapshotBaselines(paths, source.Name, range, key, Unknown));
            foreach (var (field, span) in spans.OrderBy(s => s.Span.Key, StringComparer.Ordinal).ThenBy(s => s.Span.Start)
                .ThenBy(s => fields.IndexOf(s.Field)))
            {
                var status = span.IsCleared ? FieldStatus.Cleared :
                    ReferenceEquals(span.Value, Unknown) ? FieldStatus.Unknown : FieldStatus.Known;
                var id = new EntityKey(source.Source, stream.Id, span.Run, source.Name, span.Key);
                yield return new(
                    new(group.First().Segment.Device.Key, id, field, status, status == FieldStatus.Known ? span.Value : null),
                    new(span.ObservedAt, new(source.Source, stream.Id, span.Seq)) { EffectiveAt = span.At }, span.Start, span.End);
            }
        }
    }

    private sealed record StatePart(RawSegment Segment, KindSpec Kind, string[] Dropped, long? DropAt);

    // A sample expires at the next incompatible declaration, even when that segment
    // has no sampled rows to read (the table became continuous, an event, or was removed).
    private static IEnumerable<StatePart> StateParts(RawTable table, IEnumerable<RawSegment> segments)
    {
        var declarations = segments.OrderBy(s => s.File.SegmentNo).Select(segment =>
        {
            using var db = SegmentDb.Open(segment.Path);
            var kind = SegmentSchema.Read(db, "facts", table.Source).Kinds.SingleOrDefault(k => k.Name == table.Name);
            return (Segment: segment, Kind: kind);
        }).ToArray();
        for (var i = 0; i < declarations.Length; i++)
        {
            var (segment, kind) = declarations[i];
            if (kind is not { Shape: KindShape.State }) continue;
            if (kind.Observation == ObservationKind.Sampled && i + 1 < declarations.Length)
            {
                var next = declarations[i + 1];
                var compatible = next.Kind?.CompatibleFieldsFrom(kind);
                var dropped = kind.Fields.Select(f => f.Name).Where(f => compatible?.Contains(f) != true).ToArray();
                yield return new(segment, kind, dropped, next.Segment.CreatedAt);
            }
            else yield return new(segment, kind, [], null);
        }
    }

    // Rank keys before loading any payloads. Limit whole objects across all streams so a moment
    // never shows only some fields of a selected object.
    private static IEnumerable<StateReading> RecentSamples(RawTable table, StatePart[] segments, QueryRange range, int limit)
    {
        var latest = new Dictionary<(string Stream, string Key), long>();
        var groups = segments.ToLookup(s => s.Segment.Stream.Id);
        foreach (var group in groups)
        {
            // A key can survive rollover as an empty carry. Rank only fields that
            // still exist at the start of the query, plus observations in range.
            var retired = new HashSet<string>();
            var survivors = new Dictionary<string, string[]>();
            foreach (var part in group.Reverse())
            {
                if (part.DropAt <= range.From) retired.UnionWith(part.Dropped);
                if (retired.Count > 0)
                    survivors[part.Segment.Path] = part.Kind.Fields.Select(f => f.Name).Except(retired).ToArray();
            }
            foreach (var part in group) Rank(part, survivors.GetValueOrDefault(part.Segment.Path));
        }

        void Rank(StatePart part, string[]? survivors)
        {
            var (segment, kind, _, _) = part;
            using var db = SegmentDb.Open(segment.Path);
            using var cmd = db.CreateCommand();
            var filter = "";
            var confirmation = "";
            if (survivors != null)
            {
                var present = survivors.Select(f => $"v.{SegmentDb.Identifier(f)} IS NOT NULL OR instr(','||v.unknown||',',',{f},')>0" +
                    (kind.HasCleared ? $" OR instr(','||v.cleared||',',',{f},')>0" : ""));
                filter = $" AND (v.op='gone' OR v.at>=$from OR {string.Join(" OR ", present.DefaultIfEmpty("0"))})";
                confirmation = $" AND field IN ({string.Join(",", survivors.Select(f => $"'{f}'"))})";
                cmd.Parameters.AddWithValue("$from", range.From);
            }
            else if (kind.Carry)
            {
                var present = kind.Fields.Select(f => $"v.{SegmentDb.Identifier(f.Name)} IS NOT NULL");
                filter = " AND (v.op!='carry' OR v.unknown IS NOT NULL" + (kind.HasCleared ? " OR v.cleared IS NOT NULL" : "") +
                    $" OR {string.Join(" OR ", present.DefaultIfEmpty("0"))})";
            }
            cmd.CommandText = $"""
                SELECT v.key,v.op,v.at,(SELECT max(observed_at) FROM _confirmed WHERE value_seq=v.seq AND observed_at<$to{confirmation})
                FROM {SegmentDb.Identifier(table.Name)} v WHERE v.at<$to{filter} ORDER BY v.seq
                """;
            cmd.Parameters.AddWithValue("$to", range.To);
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                SegmentDb.ReadCancellation.Value.ThrowIfCancellationRequested();
                var id = (segment.Stream.Id, rows.GetString(0));
                var at = rows.GetInt64(2);
                if (rows.GetString(1) == "gone")
                {
                    if (at <= range.From) latest.Remove(id);
                    continue;
                }
                latest[id] = Math.Max(latest.GetValueOrDefault(id), Math.Max(at, rows.Number(3) ?? at));
            }
        }
        var selected = latest.OrderByDescending(p => p.Value).ThenBy(p => p.Key.Stream, StringComparer.Ordinal)
            .ThenBy(p => p.Key.Key, StringComparer.Ordinal).Take(limit).Select(p => p.Key).ToArray();
        var readings = selected.GroupBy(id => id.Stream)
            .SelectMany(group => Samples(table, groups[group.Key], range, group.Select(id => id.Key)))
            .ToLookup(s => (s.Value.Entity.Stream, s.Value.Entity.Key));
        foreach (var id in selected)
        foreach (var reading in readings[id])
            yield return reading with { Total = latest.Count, Truncated = latest.Count > limit };
    }

    private static IEnumerable<StateReading> Samples(RawTable table, IEnumerable<StatePart> segments, QueryRange range, IEnumerable<string> keys)
    {
        var current = new Dictionary<string, Dictionary<string, StateReading>>();
        var history = new List<StateReading>();
        // Keep the value already known on entering the range, plus each subsequent change.
        void Retire(StateReading sample, long at)
        {
            if (at > range.From || sample.Stamp.At >= range.From || sample.Confirmation?.ObservedAt >= range.From)
                history.Add(sample);
        }

        var ordered = segments.ToArray();
        var first = ordered[0].Segment;
        var redefined = ordered.SelectMany(p => p.Dropped).ToHashSet();
        var parts = ordered.ToDictionary(s => s.Segment.Path);
        Dictionary<string, FieldSpec> fields = [];
        StatePart? active = null;
        void EndSegment()
        {
            if (active?.DropAt is not long at || at >= range.To || active.Dropped.Length == 0) return;
            foreach (var state in current.Values)
            foreach (var field in active.Dropped)
                if (state.Remove(field, out var old)) Retire(old, at);
        }
        string[] BeginSegment(string path)
        {
            EndSegment();
            active = parts[path];
            fields = active.Kind.Fields.ToDictionary(f => f.Name);
            return fields.Keys.ToArray();
        }
        foreach (var row in SampleRow.Read(ordered.Select(p => p.Segment.Path), table.Name,
                     before: range.To, keys: keys, beginSegment: BeginSegment))
        {
            if (row.Op == "gone")
            {
                if (current.Remove(row.Key, out var previous))
                    foreach (var old in previous.Values) Retire(old, row.At);
                continue;
            }
            if (!current.TryGetValue(row.Key, out var state)) current.Add(row.Key, state = []);
            var entity = new EntityKey(table.Source, first.Stream.Id, row.Run, table.Name, row.Key);
            var stamp = new FactStamp(row.At, new(table.Source, first.Stream.Id, row.Seq));
            var requested = row.Fields.GetValueOrDefault(FieldObservation.RequestedAtColumn) as long?;
            foreach (var (field, value) in row.Fields)
            {
                var (confirmation, inherited) = row.Confirmations.GetValueOrDefault(field);
                if (row.Repeated && confirmation == null) continue;
                var status = row.Unknown.Contains(field) ? FieldStatus.Unknown :
                    row.Cleared.Contains(field) ? FieldStatus.Cleared : FieldStatus.Known;
                if (state.TryGetValue(field, out var old))
                {
                    // A gap may hide a change. Collapse only copies of the same observation.
                    if (row.Op == "carry" && old.Stamp.At == row.At && old.Value.Entity.Run == entity.Run &&
                        old.RequestedAt == requested && old.Value.Status == status &&
                        System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(old.Value.Value, value))
                    {
                        if (confirmation == null || inherited && confirmation == old.Confirmation) continue;
                    }
                    else Retire(old, row.At);
                }
                state[field] = new(new(first.Device.Key, entity, field, status, value),
                    stamp, RequestedAt: requested, Confirmation: confirmation) { Declaration = redefined.Contains(field) ? fields[field] : null };
            }
        }
        EndSegment();
        return history.Concat(current.Values.SelectMany(s => s.Values).Select(s => s with { LastKnown = true }))
            .OrderBy(s => s.Value.Entity.Key, StringComparer.Ordinal).ThenBy(s => s.Stamp.Ref.Seq);
    }

    public static void State(JsonOutput output, Store store, string table, QueryRange range, string? device, string? key, int limit = DefaultSampleLimit)
    {
        foreach (var span in ReadState(store, table, range, device, key, limit))
            output.WriteObject(json =>
            {
                var field = span.Value;
                json.WriteString("device", field.Device);
                json.WriteString("ref", span.Stamp.Ref.ToString());
                json.WriteNumber("run", field.Entity.Run);
                json.WriteString("key", field.Entity.Key);
                json.WriteString("field", field.Field);
                if (span.Start is { } from && span.End is { } to)
                {
                    json.WriteNumber("from", from);
                    json.WriteNumber("to", to);
                }
                else
                {
                    json.WriteString("observation", "sampled");
                    json.WriteBoolean("last_known", span.LastKnown);
                    if (span.Declaration is { } declaration)
                    {
                        json.WriteString("type", declaration.SqlType);
                        json.WriteString("unit", declaration.Unit);
                    }
                    if (span.Total is int total)
                    {
                        json.WriteNumber("total", total);
                        json.WriteBoolean("truncated", span.Truncated);
                    }
                    if (span.RequestedAt is { } start) json.WriteNumber("requested_at", start);
                    if (span.Confirmation is { } confirmation)
                    {
                        json.WriteNumber("confirmed_at", confirmation.ObservedAt);
                        if (confirmation.RequestedAt is { } request) json.WriteNumber("confirmed_requested_at", request);
                        json.WriteNumber("confirmed_run", confirmation.Run);
                    }
                }
                json.WriteNumber("at", span.Stamp.At);
                if (field.Status == FieldStatus.Cleared) json.WriteString("state", "cleared");
                else if (field.Status == FieldStatus.Unknown) json.WriteString("state", "unknown");
                else
                {
                    json.WritePropertyName("value");
                    if (WriteValue(json, field.Value!) is { } length) json.WriteNumber("length", length);
                }
            });
    }
}
