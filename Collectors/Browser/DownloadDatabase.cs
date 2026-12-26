using System.Globalization;
using System.Text.Json;
using Orisumi.Capture.Segments;
using Observation = Orisumi.Collectors.Browser.BrowserDatabase.Observation;

namespace Orisumi.Collectors.Browser;

internal static class DownloadDatabase
{
    internal static void Capture(Observation o)
    {
        var prefix = $"{o.Browser}/{o.Profile}/";
        string Key(JsonElement item) => item.Integer("id") is >= 0 and var id ? prefix + id : throw new InvalidDataException("missing download ID");
        SnapshotState Read(JsonElement item, bool full)
        {
            var fields = new Dictionary<string, object?>();
            JsonElement Value(string field) => full ? item.Field(field) : item.Field(field).Field("current");
            string? Text(string field) => Value(field) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
            foreach (var (source, field) in new[] { ("url", "url"), ("finalUrl", "final_url"), ("mime", "mime_type"),
                ("state", "state"), ("filename", "local_path") })
                if (full || item.Has(source)) fields[field] = Text(source);
            if (full || item.Has("startTime")) fields["started_at"] = Time(Text("startTime"));
            if (full || item.Has("totalBytes"))
                fields["total_bytes"] = Value("totalBytes") is { ValueKind: JsonValueKind.Number } n && n.GetDouble() >= 0 ? (long)n.GetDouble() : null;
            var state = full || item.Has("state") ? Text("state") : o.Round.GetState("download", Key(item))?.Values.GetValueOrDefault("state");
            if (Equals(state, "in_progress")) return Observation.Fields(fields, ["ended_at"]);
            if (full || item.Has("endTime") || item.Has("state") && o.Round.GetState("download", Key(item))?.Values.GetValueOrDefault("state") as string == "in_progress")
                fields["ended_at"] = Time(Text("endTime"));
            return Observation.Fields(fields);
        }

        switch (o.Kind)
        {
            case "snapshot":
                var items = new Dictionary<string, SnapshotState>();
                foreach (var item in o.Data.Elements()) items[Key(item)] = Read(item, true);
                o.Reconcile("download", items, prefix, true);
                o.FinishSnapshot();
                break;
            case "created" or "changed": o.Patch("download", Key(o.Data), Read(o.Data, o.Kind == "created")); break;
            case "erased": o.Gone("download", Key(o.Data)); break;
            default: throw new InvalidDataException("invalid download event");
        }
    }

    private static long? Time(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
        DateTimeStyles.RoundtripKind, out var parsed) ? parsed.ToUnixTimeMilliseconds() : null;
}
