using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Query.Day;

namespace Orisumi.Query;

// Corrections supersede earlier observations, but different source devices are independent measurements.
// A night is reported again while it goes on, each time under a later waking, so its bedtime tells it from other nights.
internal static class XiaomiSamples
{
    private sealed record Reading(FactStamp Stamp, long Time, long? Updated, string? Zone, long? Offset, string Content);

    internal static void Read(string source, IReadOnlyList<FactStream> streams, DeviceDays days)
    {
        var sink = days.Events;
        if (sink?.Emits(source) == false) return;
        var latest = new Dictionary<(string Account, string Metric, string? Sid, long Start, string? SportKey), Reading>();
        // Sleep is filed under the time of waking, so a night under way at the end of the range is filed after it.
        foreach (var stream in streams)
        foreach (var row in SegmentRows.Read(stream.Paths, """
            SELECT seq,at,account,metric,sid,sampled_at,updated_at,zone_name,zone_offset,content,sport_key
            FROM sample WHERE sampled_at >= $from AND (sampled_at < $to OR metric='sleep' AND sampled_at < $to + 86400000) ORDER BY seq
            """, days.Range.From, days.Range.To))
        {
            var metric = row.GetString(3);
            if (sink?.Wants(metric) == false) continue;
            var (time, content) = (row.GetInt64(5), row.GetString(9));
            var start = metric == "sleep" ? Time(JsonNode.Parse(content), "bedtime") ?? time : time;
            var id = (row.GetString(2), metric, row.Text(4), start, row.Text(10));
            var stamp = new FactStamp(row.GetInt64(1), new(source, stream.Id, row.GetInt64(0)));
            var updated = row.Number(6);
            if (latest.TryGetValue(id, out var old) && (Nullable.Compare(old.Updated, updated) > 0 ||
                old.Updated == updated && FactStamp.Latest(old.Stamp, stamp) == old.Stamp)) continue;
            latest[id] = new(stamp, time, updated, row.Text(7), row.Number(8), content);
        }
        foreach (var (id, record) in latest)
        {
            if (sink == null)
            {
                if (record.Time >= days.Range.To) continue;
                var counts = days.At(record.Time).Rows;
                if (!counts.TryGetValue(source, out var metrics)) counts[source] = metrics = [];
                metrics[id.Metric] = metrics.GetValueOrDefault(id.Metric) + 1;
                continue;
            }
            var value = JsonNode.Parse(record.Content);
            var data = new JsonObject
            {
                ["account"] = id.Account, ["sid"] = id.Sid, ["sport_key"] = id.SportKey, ["updated_at"] = record.Updated,
                ["zone_name"] = record.Zone, ["zone_offset"] = record.Offset, ["value"] = value
            };
            var (at, end) = (record.Time, (long?)null);
            if (id.Metric == "sleep" && Time(value, "bedtime") is { } asleep && Time(value, "wake_up_time") is { } awake && asleep < awake)
            {
                (at, end) = (Math.Max(asleep, days.Range.From), Math.Min(awake, days.Range.To));
                if (at >= end) continue;
                // The whole night, also where the range cuts it.
                data["stages"] = Stages(value!, days.Range);
            }
            else if (at >= days.Range.To) continue;
            sink.Add(source, id.Metric, at, $"{id.Metric} · {record.Content}", record.Stamp, data, end);
        }
    }

    private static JsonArray Stages(JsonNode value, QueryRange range)
    {
        var stages = new JsonArray();
        foreach (var item in value["items"] as JsonArray ?? [])
        {
            if (Time(item, "start_time") is not { } start || Time(item, "end_time") is not { } end) continue;
            var state = Number(item, "state");
            stages.Add((JsonNode)new JsonObject
            {
                ["at"] = range.Format(start), ["end"] = range.Format(end),
                ["stage"] = state switch { 2 => "deep", 3 => "light", 4 => "rem", 5 => "awake", _ => $"unknown:{state}" }
            });
        }
        return stages;
    }

    private static long? Number(JsonNode? node, string field) =>
        node is JsonObject item && item[field] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private static long? Time(JsonNode? node, string field) => Number(node, field) * 1000;
}
