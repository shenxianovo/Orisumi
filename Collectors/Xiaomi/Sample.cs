using System.Text.Json;
using Orisumi.Capture.Segments;

namespace Orisumi.Collectors.Xiaomi;

internal sealed record Sample(JsonElement Row, string Metric, string? SportKey, string? Sid, long Time, long? Updated,
    string? Zone, long? Offset, string Content)
{
    internal static Sample Parse(JsonElement row, string metric)
    {
        if (row.ValueKind != JsonValueKind.Object) throw new InvalidDataException("record");
        var at = Number(row, "time") ?? throw new InvalidDataException("time");
        var updated = Number(row, "update_time");
        var key = Text(row, "key");
        if (metric != "sport" && key != null) metric = key;
        if (!DriftProbe.IsName(metric) || at is <= 0 or > 253402300799) throw new InvalidDataException("record");
        var value = row.Required("value");
        var content = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        using var json = JsonDocument.Parse(content);
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("value");
        return new(row, metric, metric == "sport" ? key : null, Text(row, "sid"), at, updated,
            Text(row, "zone_name"), Number(row, "zone_offset"), content);

        static string? Text(JsonElement row, string name) =>
            !row.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null ? null :
            value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : throw new InvalidDataException(name);
        static long? Number(JsonElement row, string name) =>
            Text(row, name) is not { } value ? null : long.TryParse(value, out var n) ? n : throw new InvalidDataException(name);
    }

    internal bool Write(SegmentRound round, string account, long at, Dictionary<string, Revision> seen)
    {
        var id = $"{Metric}:{SportKey?.Length}:{SportKey}:{Sid?.Length}:{Sid}:{Time}";
        var hash = Keychain.Hash($"{Zone}:{Offset}:{Content}");
        if (seen.TryGetValue(id, out var previous) &&
            (Nullable.Compare(previous.Updated, Updated) > 0 || previous.Hash == hash && previous.Updated == Updated))
            return false;
        var sampled = checked(Time * 1000);
        round.WriteEvent("sample", at, new Dictionary<string, object?>
        {
            ["account"] = account, ["metric"] = Metric, ["sport_key"] = SportKey, ["sid"] = Sid, ["sampled_at"] = sampled,
            ["updated_at"] = checked(Updated * 1000), ["zone_name"] = Zone, ["zone_offset"] = Offset,
            ["content"] = Content
        }, eventAtUtcMs: sampled);
        seen[id] = new(Updated, hash);
        return true;
    }
}
