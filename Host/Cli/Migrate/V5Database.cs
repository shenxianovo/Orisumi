using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Cli.Migrate;

internal sealed class V5Row : Dictionary<string, object?>
{
    internal object? Optional(string name) => this.GetValueOrDefault(name);
    internal string? Text(string name) => Optional(name) switch
    {
        null => null, string text => text, _ => throw new InvalidDataException($"Expected text in {name}")
    };
    internal long? Number(string name) => Optional(name) switch
    {
        null => null, long number => number, _ => throw new InvalidDataException($"Expected integer in {name}")
    };
    internal long Id(string name) => Number(name) ?? throw new InvalidDataException($"Missing integer {name}");
    internal string Key(string name) => Optional(name) switch
    {
        string text => text, long id => id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => throw new InvalidDataException($"Invalid v5 key {name}")
    };
    internal long Run => Id("run_id");
    internal long At => Id("observed_at_utc_ms");
    internal long Order => Number("run_sequence") ?? Number("observation_id") ?? 0;

    // Bare field names copy a column. A pair renames the source column to a v6 field.
    internal Dictionary<string, object?> Fields(params string[] columns)
    {
        var values = new Dictionary<string, object?>();
        foreach (var column in columns)
        {
            var parts = column.Split('=');
            if (TryGetValue(parts[^1], out var value)) values.Add(parts[0], value);
        }
        return values;
    }

    internal string Json()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in this)
            {
                switch (value)
                {
                    case null: writer.WriteNull(name); break;
                    case long n: writer.WriteNumber(name, n); break;
                    case double n: writer.WriteNumber(name, n); break;
                    case string s: writer.WriteString(name, s); break;
                    default: throw new InvalidDataException($"Unexpected JSON column {name}");
                }
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}

internal sealed partial class V5Database(SqliteConnection db)
{
    internal IEnumerable<V5Row> Rows(string table, bool required = false)
    {
        using var cmd = db.CreateCommand();
        if (cmd.Scalar("SELECT 1 FROM sqlite_schema WHERE type='table' AND name=$p0", table) == null)
        {
            if (required) throw new InvalidDataException($"Missing v5 table {table}");
            yield break;
        }
        cmd.CommandText = $"SELECT * FROM {SegmentDb.Identifier(table)}";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var row = new V5Row();
            for (var i = 0; i < r.FieldCount; i++) row.Add(r.GetName(i), r.IsDBNull(i) ? null : r.GetValue(i));
            yield return row;
        }
    }

    private Dictionary<string, V5Row> Index(string table, string key) => Rows(table).ToDictionary(r => r.Key(key));
    private ILookup<string, V5Row> Children(string table) => Rows(table).ToLookup(r => r.Key("observation_id"));

    internal void Convert(string source, V5SegmentBuilder writer)
    {
        var hosts = Index("host_observations", "observation_id");
        var configs = Index(source == "browser" ? "browser_runs" : "capture_run_configuration", "run_id");
        foreach (var r in Rows("capture_runs", required: true))
        {
            string? host = null;
            if (r.Optional("host_observation_id") is { } id && hosts.Count > 0) host = hosts[id.ToString()!].Json();
            writer.Register([r.Run, r.Id("started_at_utc_ms"), r.Number("stopped_at_utc_ms"), r.Number("confirmed_until_utc_ms"),
                r.Text("stop_reason"), r.Text("error"), r.Text("collector_version"), host, configs.GetValueOrDefault(r.Key("run_id"))?.Json()]);
        }
        foreach (var r in Rows("capture_read_failures"))
            writer.Add(r.Run, r.At, r.Order, round => round.WriteCoverage(r.Text("scope") ?? (source is "macos" or "windows" ? "foreground" : source),
                source is "macos" or "windows" ? "notification" : "read", r.At, r.At, "read_failed", r.Key("error")));
        switch (source)
        {
            case "macos": case "windows": Desktop(writer, source == "windows"); break;
            case "browser": Browser(writer); break;
            case "claude": Claude(writer); break;
            case "codex": Codex(writer); break;
            case "sync": Sync(writer); break;
            default: throw new InvalidDataException($"Unsupported v5 source {source}");
        }
    }

    private void Sync(V5SegmentBuilder w)
    {
        var sessions = Index("sync_sessions", "session_id");
        foreach (var (id, r) in sessions)
        {
            var at = r.Id("ended_at_utc_ms");
            var fields = r.Fields("role", "peer_endpoint", "peer_instance", "peer_device_key", "peer_version",
                "started_at=started_at_utc_ms", "ended_at=ended_at_utc_ms", "outcome", "error", "bytes_sent", "bytes_received");
            fields["session_id"] = "v5-" + id;
            w.Add(r.Run, at, 0, round => round.WriteEvent("session", at, fields, eventAtUtcMs: r.Id("started_at_utc_ms")));
        }
        foreach (var table in new[] { "sync_clock_samples", "sync_transfers" })
        foreach (var r in Rows(table))
        {
            var session = sessions[r.Key("session_id")];
            var at = session.Id("ended_at_utc_ms");
            var sample = table == "sync_clock_samples";
            var fields = sample ? r.Fields("sample_index", "local_sent_us=local_sent_at_utc_us", "peer_received_us=peer_received_at_utc_us",
                "peer_sent_us=peer_sent_at_utc_us", "local_received_us=local_received_at_utc_us") :
                r.Fields("direction", "source", "outcome", "reason", "size_bytes", "pages", "payload_bytes", "stream_id=database_id",
                    "progress_run=progress_run_id", "progress_at=progress_at_utc_ms");
            fields["session_id"] = "v5-" + r.Key("session_id");
            if (!sample) { fields["category"] = "facts"; fields["segment"] = "v5"; fields["mode"] = "hot_pages"; }
            w.Add(session.Run, at, 1, round => round.WriteEvent(sample ? "clock_sample" : "transfer", at, fields));
        }
    }
}
