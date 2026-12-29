using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Capture.Segments;

public enum KindShape { State, Event }
public enum ObservationKind { Continuous, Sampled, Event }
public enum IdentityScope { Device, Profile, Account, Global }

public sealed record FieldSpec(string Name, string SqlType, string Description, string Unit = "", string Channel = "",
    string Together = "", string EmptyMeaning = "", bool NotNull = false)
{
    // Matches SQLite TEXT affinity (TEXT, CHAR, CLOB). Text emptiness uses '', never cleared.
    internal bool IsText => SqlType.Contains("TEXT", StringComparison.OrdinalIgnoreCase) ||
        SqlType.Contains("CHAR", StringComparison.OrdinalIgnoreCase) ||
        SqlType.Contains("CLOB", StringComparison.OrdinalIgnoreCase);
}

public sealed record KindSpec(string Name, ObservationKind Observation, IdentityScope IdentityScope, bool Carry, string Mode, string KeyMeaning,
    string Description, string Limitations, IReadOnlyList<FieldSpec> Fields, bool HasCleared = false, bool MinimalEnvelope = false)
{
    public IReadOnlyList<FieldSpec> Fields
    {
        get;
        init => field = Array.AsReadOnly(value.ToArray());
    } = Array.AsReadOnly(Fields.ToArray());
    public KindShape Shape => Observation == ObservationKind.Event ? KindShape.Event : KindShape.State;
    internal string ObservationText => Observation switch
    {
        ObservationKind.Continuous => "continuous",
        ObservationKind.Sampled => "sampled",
        ObservationKind.Event => "event",
        _ => throw new ArgumentOutOfRangeException(nameof(Observation))
    };
    internal string IdentityScopeText => IdentityScope switch
    {
        IdentityScope.Device => "device",
        IdentityScope.Profile => "profile",
        IdentityScope.Account => "account",
        IdentityScope.Global => "global",
        _ => throw new ArgumentOutOfRangeException(nameof(IdentityScope))
    };
    internal string ShapeText => Shape.ToString().ToLowerInvariant();
    internal IEnumerable<IGrouping<string, FieldSpec>> Groups => Fields.Where(f => f.Together != "").GroupBy(f => f.Together);

    // A null result ends the object's identity. An empty set still preserves the object itself.
    internal HashSet<string>? CompatibleFieldsFrom(KindSpec previous)
    {
        if (Observation != previous.Observation || IdentityScope != previous.IdentityScope) return null;
        var before = previous.Fields.ToDictionary(f => f.Name);
        var compatible = Fields.Where(f => before.TryGetValue(f.Name, out var old) &&
            string.Equals(f.SqlType, old.SqlType, StringComparison.OrdinalIgnoreCase) &&
            f.Unit == old.Unit && f.Together == old.Together).Select(f => f.Name).ToHashSet();
        // A removed, added or redefined member invalidates the whole observation group.
        foreach (var group in previous.Groups.Concat(Groups))
            if (group.Any(f => !compatible.Contains(f.Name)))
                compatible.ExceptWith(group.Select(f => f.Name));
        return compatible;
    }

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
            if (!tables.Add(k.Name) || k.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase) ||
                !Enum.IsDefined(k.Observation) || !Enum.IsDefined(k.IdentityScope) ||
                (k.MinimalEnvelope && k.Shape != KindShape.Event) ||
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
                    (k.Observation == ObservationKind.Sampled && f.Name == FieldObservation.RequestedAtColumn &&
                        (f.SqlType != "INTEGER" || f.Unit != "utc_ms")) ||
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
                Add(k.ShapeText);
                Add(k.ObservationText);
                Add(k.IdentityScopeText);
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
    internal static IEnumerable<string> Tables => SegmentDescriptions.Tables.Keys;

    internal const string SharedDdl = """
        CREATE TABLE _readme (singleton INTEGER PRIMARY KEY CHECK(singleton = 1), text TEXT NOT NULL);
        CREATE TABLE _segment (
            singleton INTEGER PRIMARY KEY CHECK(singleton = 1), contract_version INTEGER NOT NULL,
            category TEXT NOT NULL CHECK(category IN ('facts','statements','readings')),
            stream_id TEXT NOT NULL CHECK(length(stream_id) = 32), source TEXT NOT NULL,
            segment_no INTEGER NOT NULL CHECK(segment_no >= 1), revision INTEGER NOT NULL CHECK(revision >= 1),
            schema_hash TEXT NOT NULL, platform TEXT NOT NULL, hardware_uuid TEXT, machine_guid TEXT,
            created_at INTEGER NOT NULL, sealed_at INTEGER, event_time_min INTEGER, event_time_max INTEGER,
            observed_time_min INTEGER, observed_time_max INTEGER, seq_min INTEGER, seq_max INTEGER,
            write_version INTEGER NOT NULL DEFAULT 0 CHECK(write_version >= 0));
        CREATE TABLE _kinds (
            name TEXT PRIMARY KEY, shape TEXT NOT NULL CHECK(shape IN ('state','event')),
            observation TEXT NOT NULL CHECK(observation IN ('continuous','sampled','event')),
            identity_scope TEXT NOT NULL CHECK(identity_scope IN ('device','profile','account','global')),
            carry INTEGER NOT NULL CHECK(carry IN (0,1)), mode TEXT NOT NULL, key_meaning TEXT NOT NULL,
            description TEXT NOT NULL, limitations TEXT NOT NULL);
        CREATE TABLE _fields (
            kind TEXT NOT NULL REFERENCES _kinds(name), ordinal INTEGER NOT NULL, name TEXT NOT NULL, sql_type TEXT NOT NULL,
            unit TEXT NOT NULL, channel TEXT NOT NULL, together TEXT NOT NULL, empty_meaning TEXT NOT NULL,
            description TEXT NOT NULL, PRIMARY KEY(kind,name));
        CREATE TABLE _runs (
            run INTEGER PRIMARY KEY, started_at INTEGER NOT NULL, stopped_at INTEGER, confirmed_until_at INTEGER,
            stop_reason TEXT CHECK(stop_reason IN ('completed','failed')), error TEXT, collector_identity TEXT,
            host_json TEXT, config_json TEXT, CHECK((stopped_at IS NULL) = (stop_reason IS NULL)),
            CHECK((stop_reason IS 'failed') = (error IS NOT NULL)));
        CREATE TABLE _confirmed (
            value_seq INTEGER NOT NULL, field TEXT NOT NULL, requested_at INTEGER, observed_at INTEGER NOT NULL,
            confirmed_run INTEGER NOT NULL REFERENCES _runs(run),
            inherited INTEGER NOT NULL DEFAULT 0 CHECK(inherited IN (0,1)), PRIMARY KEY(value_seq, field)
        ) WITHOUT ROWID;
        CREATE TABLE _coverage (
            seq INTEGER PRIMARY KEY, run INTEGER NOT NULL REFERENCES _runs(run), scope TEXT NOT NULL, mode TEXT NOT NULL,
            start_at INTEGER NOT NULL, end_at INTEGER, evidence TEXT NOT NULL, detail TEXT);
        CREATE TABLE channel (
            seq INTEGER PRIMARY KEY, run INTEGER NOT NULL REFERENCES _runs(run), at INTEGER NOT NULL, name TEXT NOT NULL,
            available INTEGER CHECK(available IN (0,1)), mode TEXT, reason TEXT);
        CREATE TABLE _progress (scope TEXT PRIMARY KEY, value_json TEXT NOT NULL);
        """;

    internal static void Create(SqliteCommand cmd, StreamSchema schema)
    {
        cmd.Execute(SharedDdl);
        cmd.InsertRow("_readme", 1, SegmentDescriptions.Readme(schema));
        foreach (var k in schema.Kinds)
        {
            cmd.Execute(k.Ddl);
            cmd.InsertRow("_kinds", k.Name, k.ShapeText, k.ObservationText, k.IdentityScopeText, k.Carry, k.Mode, k.KeyMeaning, k.Description, k.Limitations);
            for (var i = 0; i < k.Fields.Count; i++)
            {
                var f = k.Fields[i];
                cmd.InsertRow("_fields", k.Name, i, f.Name, f.SqlType, f.Unit, f.Channel, f.Together, f.EmptyMeaning, f.Description);
            }
        }
    }

    internal static ObservationKind ParseObservation(string value) => value switch
    {
        "continuous" => ObservationKind.Continuous,
        "sampled" => ObservationKind.Sampled,
        "event" => ObservationKind.Event,
        _ => throw new InvalidDataException($"Invalid observation: {value}")
    };

    internal static StreamSchema Read(SqliteConnection db, string category, string source)
    {
        var kinds = new List<KindSpec>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT name,shape,observation,identity_scope,carry,mode,key_meaning,description,limitations FROM _kinds ORDER BY name";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var name = r.GetString(0);
            var columns = SegmentDb.Columns(db, name);
            var observation = ParseObservation(r.GetString(2));
            var scope = r.GetString(3) switch
            {
                "device" => IdentityScope.Device,
                "profile" => IdentityScope.Profile,
                "account" => IdentityScope.Account,
                "global" => IdentityScope.Global,
                var invalid => throw new InvalidDataException($"Invalid identity scope: {invalid}")
            };
            var isEvent = observation == ObservationKind.Event;
            if (r.GetString(1) != (isEvent ? "event" : "state"))
                throw new InvalidDataException($"Invalid kind declaration: {name} (shape and observation disagree)");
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
                    rows.GetString(6), rows.GetString(7), isEvent && columns.TryGetValue(field, out var c) && c.NotNull));
            }
            kinds.Add(new(name, observation, scope, r.GetBoolean(4), r.GetString(5),
                r.GetString(6), r.GetString(7), r.GetString(8), list, !isEvent && columns.ContainsKey("cleared"),
                isEvent && !columns.ContainsKey("via")));
        }
        return new(category, source, kinds);
    }
}
