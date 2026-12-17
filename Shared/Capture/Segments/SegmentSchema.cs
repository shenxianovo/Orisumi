using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Capture.Segments;

public enum KindShape { State, Event, Attr }

public sealed record FieldSpec(string Name, string SqlType, string Description, string Unit = "", string Channel = "",
    string Together = "", string EmptyMeaning = "", bool NotNull = false)
{
    // Matches SQLite TEXT affinity (TEXT, CHAR, CLOB). Text emptiness uses '', never cleared.
    internal bool IsText => SqlType.Contains("TEXT", StringComparison.OrdinalIgnoreCase) ||
        SqlType.Contains("CHAR", StringComparison.OrdinalIgnoreCase) ||
        SqlType.Contains("CLOB", StringComparison.OrdinalIgnoreCase);
}

public sealed record KindSpec(string Name, KindShape Shape, int Version, bool Carry, string Mode, string KeyMeaning,
    string Description, string Limitations, IReadOnlyList<FieldSpec> Fields, bool HasCleared = false, bool MinimalEnvelope = false)
{
    public IReadOnlyList<FieldSpec> Fields
    {
        get;
        init => field = Array.AsReadOnly(value.ToArray());
    } = Array.AsReadOnly(Fields.ToArray());
    internal string ShapeText => Shape.ToString().ToLowerInvariant();
    internal IEnumerable<IGrouping<string, FieldSpec>> Groups => Fields.Where(f => f.Together != "").GroupBy(f => f.Together);

    internal void ValidateTogether(Func<string, bool> mentioned)
    {
        foreach (var group in Groups)
            if (group.Any(f => mentioned(f.Name)) && !group.All(f => mentioned(f.Name)))
                throw new ArgumentException($"Incomplete together group {Name}.{group.Key}");
    }

    internal IEnumerable<string> Columns()
    {
        yield return "seq INTEGER PRIMARY KEY";
        if (Shape != KindShape.Event) yield return "obs INTEGER NOT NULL";
        yield return "run INTEGER NOT NULL REFERENCES _runs(run)";
        yield return "at INTEGER NOT NULL";
        if (!MinimalEnvelope) yield return "via TEXT";
        if (Shape != KindShape.Event)
        {
            yield return "key TEXT NOT NULL";
            yield return "op TEXT NOT NULL CHECK(op IN ('set','gone','carry'))";
            if (Shape == KindShape.Attr)
            {
                yield return "attr TEXT NOT NULL";
                yield return "value TEXT";
                yield break;
            }
            yield return "unknown TEXT";
            if (HasCleared) yield return "cleared TEXT";
        }
        foreach (var field in Fields)
        {
            // SQLite accepts type names such as DOUBLE PRECISION. Quote a declaration as one type
            // token so external metadata cannot introduce additional SQL clauses.
            var type = field.SqlType.Replace("\"", "\"\"");
            yield return $"{SegmentDb.Identifier(field.Name)} \"{type}\"" + (field.NotNull ? " NOT NULL" : "");
        }
    }

    internal IEnumerable<string> ColumnNames => Columns().Select(c => c[..c.IndexOf(' ')].Trim('"'));

    internal string Ddl => $"CREATE TABLE {SegmentDb.Identifier(Name)} ({string.Join(", ", Columns())})";
}

public sealed record StreamSchema(string Category, string Source, IReadOnlyList<KindSpec> Kinds)
{
    public IReadOnlyList<KindSpec> Kinds
    {
        get;
        init => field = Ordered(value);
    } = Ordered(Kinds);

    private static IReadOnlyList<KindSpec> Ordered(IReadOnlyList<KindSpec> kinds) =>
        Array.AsReadOnly(kinds.OrderBy(k => k.Name, StringComparer.Ordinal).ToArray());

    internal void Validate()
    {
        Store.ValidateSegmentSource(Category, Source);
        var tables = new HashSet<string>(SegmentSchema.Tables, StringComparer.OrdinalIgnoreCase);
        foreach (var k in Kinds)
        {
            if (!tables.Add(k.Name) || k.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase) || !Enum.IsDefined(k.Shape) || (k.MinimalEnvelope && k.Shape != KindShape.Event) ||
                (k.HasCleared && k.Shape != KindShape.State) || (k.Shape == KindShape.Event && k.Carry))
                throw new ArgumentException($"Invalid kind declaration: {k.Name}");
            SegmentDb.Identifier(k.Name);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Reserve optional envelope columns too: readers infer the envelope from these names.
            if (k.Shape == KindShape.State) names.UnionWith(["seq", "obs", "run", "at", "via", "key", "op", "unknown", "cleared"]);
            if (k.Shape == KindShape.Event) names.UnionWith(["seq", "run", "at", "via"]);
            foreach (var f in k.Fields)
            {
                SegmentDb.Identifier(f.Name);
                if (!names.Add(f.Name) || string.IsNullOrWhiteSpace(f.SqlType) || f.SqlType.Contains('\0') ||
                    (k.Shape != KindShape.Event && f.NotNull))
                    throw new ArgumentException($"Invalid field declaration: {k.Name}.{f.Name}");
            }
            // Fields observed together must share one channel dependency so partial outage cannot split the group.
            foreach (var group in k.Groups)
                if (group.Select(f => f.Channel).Distinct(StringComparer.Ordinal).Count() > 1)
                    throw new ArgumentException($"Mixed channels in together group: {k.Name}.{group.Key}");
        }
    }

    public string SchemaHash
    {
        get
        {
            Validate();
            var canonical = new StringBuilder();
            Add(SegmentSchema.SharedDdl.ReplaceLineEndings("\n"));
            foreach (var k in Kinds)
            {
                Add(k.Ddl);
                Add(k.Name);
                Add(k.Version.ToString(CultureInfo.InvariantCulture));
                Add(k.ShapeText);
                Add(k.Carry ? "1" : "0");
                Add(k.Mode);
                Add(k.KeyMeaning);
                Add(k.Description);
                Add(k.Limitations);
                Add(k.Fields.Count.ToString(CultureInfo.InvariantCulture));
                foreach (var f in k.Fields)
                    foreach (var value in new[] { f.Name, f.SqlType, f.Unit, f.Channel, f.Together, f.EmptyMeaning, f.Description })
                        Add(value);
            }
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())).AsSpan(0, 8));

            // UTF-8 byte lengths make embedded punctuation, newlines and non-ASCII descriptions unambiguous.
            void Add(string value) => canonical.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        }
    }
}

internal static class SegmentSchema
{
    internal static readonly string[] Tables = ["_readme", "_segment", "_kinds", "_fields", "_runs", "_coverage", "channel", "_progress"];
    internal const string SharedDdl = """
        CREATE TABLE _readme (singleton INTEGER PRIMARY KEY CHECK(singleton = 1), text TEXT NOT NULL);
        CREATE TABLE _segment (
            singleton INTEGER PRIMARY KEY CHECK(singleton = 1), contract_version INTEGER NOT NULL,
            category TEXT NOT NULL CHECK(category IN ('facts','statements','readings')),
            stream_id TEXT NOT NULL CHECK(length(stream_id) = 32), source TEXT NOT NULL,
            segment_no INTEGER NOT NULL CHECK(segment_no >= 1), revision INTEGER NOT NULL CHECK(revision >= 1),
            schema_hash TEXT NOT NULL, platform TEXT NOT NULL, hardware_uuid TEXT, machine_guid TEXT,
            created_at INTEGER NOT NULL, sealed_at INTEGER, event_time_min INTEGER, event_time_max INTEGER,
            observed_time_min INTEGER, observed_time_max INTEGER, seq_min INTEGER, seq_max INTEGER);
        CREATE TABLE _kinds (
            name TEXT PRIMARY KEY, version INTEGER NOT NULL, shape TEXT NOT NULL CHECK(shape IN ('state','event','attr')),
            carry INTEGER NOT NULL CHECK(carry IN (0,1)), mode TEXT NOT NULL, key_meaning TEXT NOT NULL,
            description TEXT NOT NULL, limitations TEXT NOT NULL);
        CREATE TABLE _fields (
            kind TEXT NOT NULL REFERENCES _kinds(name), ordinal INTEGER NOT NULL, name TEXT NOT NULL, sql_type TEXT NOT NULL,
            unit TEXT NOT NULL, channel TEXT NOT NULL, together TEXT NOT NULL, empty_meaning TEXT NOT NULL,
            description TEXT NOT NULL, PRIMARY KEY(kind,name));
        CREATE TABLE _runs (
            run INTEGER PRIMARY KEY, started_at INTEGER NOT NULL, stopped_at INTEGER, confirmed_until_at INTEGER,
            stop_reason TEXT CHECK(stop_reason IN ('completed','failed')), error TEXT, collector_version TEXT,
            host_json TEXT, config_json TEXT, CHECK((stopped_at IS NULL) = (stop_reason IS NULL)),
            CHECK((stop_reason IS 'failed') = (error IS NOT NULL)));
        CREATE TABLE _coverage (
            seq INTEGER PRIMARY KEY, run INTEGER NOT NULL REFERENCES _runs(run), scope TEXT NOT NULL, mode TEXT NOT NULL,
            start_at INTEGER NOT NULL, end_at INTEGER, evidence TEXT NOT NULL, detail TEXT);
        CREATE TABLE channel (
            seq INTEGER PRIMARY KEY, run INTEGER NOT NULL REFERENCES _runs(run), at INTEGER NOT NULL, name TEXT NOT NULL,
            available INTEGER CHECK(available IN (0,1)), mode TEXT, reason TEXT);
        CREATE TABLE _progress (scope TEXT PRIMARY KEY, value_json TEXT NOT NULL);
        """;

    private const string Readme = """
        Orisumi segment contract 1. All timestamps are Unix milliseconds in UTC. _segment identifies the stream,
        source, device, revision and time envelope. Select the highest revision of each segment number. A sealed
        segment is an immutable, standalone SQLite file. A live segment may have committed pages in its WAL.
        (stream_id, seq) permanently addresses one observation row across all kinds, channels and coverage rows.
        seq orders writes, even if clocks move backwards or the source supplies an earlier event time.

        _kinds describes each payload table. Events record individual occurrences. State rows patch a native
        text key. Attr rows patch one named attribute of an open object; a NULL attribute value means unreadable.
        obs groups rows from one observation. A set starts or updates an object, gone ends it, carry supplies
        a baseline for reading a later segment independently. Carry retains the original run and observation time.
        _fields lists fields in declaration order, including their SQL type, unit, channel, and limitations on
        interpreting empty values. Fields sharing a nonempty together name are observed as a group.

        In a state patch, NULL omits the field and retains its previous value. Empty text ('') is a known value.
        unknown lists fields that could not be read. cleared lists explicitly empty non-text fields. Both lists
        are comma-separated field names, with NULL for no names. A listed field has a NULL business column.
        A complete snapshot records only changes and disappearances, followed by a point in _coverage.
        A failed read records a coverage diagnostic. _progress contains transactional source cursors.

        Fold in segment and seq order, ignoring repeated carry baselines when joining segments. End a field span
        at its next change, disappearance or run end (stopped_at, otherwise confirmed_until_at). Clip to the
        half-open query interval and the field's channel availability. A run alone cannot establish availability.
        """;

    internal static void Create(SqliteCommand cmd, StreamSchema schema)
    {
        cmd.Execute(SharedDdl);
        cmd.InsertRow("_readme", 1, Readme + $"\n\n{schema.Category}/{schema.Source}: " + string.Join(", ", schema.Kinds.Select(k => k.Name)));
        foreach (var k in schema.Kinds)
        {
            cmd.Execute(k.Ddl);
            cmd.InsertRow("_kinds", k.Name, k.Version, k.ShapeText, k.Carry, k.Mode, k.KeyMeaning, k.Description, k.Limitations);
            for (var i = 0; i < k.Fields.Count; i++)
            {
                var f = k.Fields[i];
                cmd.InsertRow("_fields", k.Name, i, f.Name, f.SqlType, f.Unit, f.Channel, f.Together, f.EmptyMeaning, f.Description);
            }
        }
    }

    internal static StreamSchema Read(SqliteConnection db, string category, string source)
    {
        var kinds = new List<KindSpec>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT name,version,shape,carry,mode,key_meaning,description,limitations FROM _kinds ORDER BY name";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var name = r.GetString(0);
            var columns = SegmentDb.Columns(db, name);
            var shape = r.GetString(2) switch
            {
                "state" => KindShape.State,
                "event" => KindShape.Event,
                "attr" => KindShape.Attr,
                var invalid => throw new InvalidDataException($"Invalid shape: {invalid}")
            };
            using var fields = db.CreateCommand();
            fields.CommandText = "SELECT ordinal,name,sql_type,description,unit,channel,together,empty_meaning FROM _fields WHERE kind=$name ORDER BY ordinal";
            fields.Parameters.AddWithValue("$name", name);
            using var rows = fields.ExecuteReader();
            var list = new List<FieldSpec>();
            while (rows.Read())
            {
                if (rows.GetInt32(0) != list.Count) throw new InvalidDataException($"Invalid _fields ordinal: {name}");
                var field = rows.GetString(1);
                list.Add(new(field, rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetString(5),
                    rows.GetString(6), rows.GetString(7), shape == KindShape.Event && columns.TryGetValue(field, out var c) && c.NotNull));
            }
            kinds.Add(new(name, shape, r.GetInt32(1), r.GetBoolean(3), r.GetString(4), r.GetString(5), r.GetString(6),
                r.GetString(7), list, shape == KindShape.State && columns.ContainsKey("cleared"),
                shape == KindShape.Event && !columns.ContainsKey("via")));
        }
        return new(category, source, kinds);
    }
}
