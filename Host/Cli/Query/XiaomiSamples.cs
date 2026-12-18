using Orisumi.Capture.Segments;
using Orisumi.Cli.Day;
using System.Text.Json.Nodes;

namespace Orisumi.Cli;

// Corrections supersede earlier observations, but different source devices are independent measurements.
internal static class XiaomiSamples
{
    private sealed record Reading(FactStamp Stamp, long? Updated, string? Zone, long? Offset, string Content);

    internal static void Read(string source, IReadOnlyList<FactStream> streams, DeviceDays days)
    {
        var sink = days.Events;
        if (sink?.Emits(source) == false) return;
        var latest = new Dictionary<(string Account, string Metric, string? Sid, long Time, string? SportKey), Reading>();
        foreach (var stream in streams)
        foreach (var row in SegmentRows.Read(stream.Paths, """
            SELECT seq,at,account,metric,sid,sampled_at,updated_at,zone_name,zone_offset,content,sport_key
            FROM sample WHERE sampled_at >= $from AND sampled_at < $to ORDER BY seq
            """, days.Range.From, days.Range.To))
        {
            var metric = row.GetString(3);
            if (sink?.Wants(metric) == false) continue;
            var id = (row.GetString(2), metric, row.Text(4), row.GetInt64(5), row.Text(10));
            var stamp = new FactStamp(row.GetInt64(1), new(source, stream.Id, row.GetInt64(0)));
            var updated = row.Number(6);
            if (latest.TryGetValue(id, out var old) && (Nullable.Compare(old.Updated, updated) > 0 ||
                old.Updated == updated && FactStamp.Latest(old.Stamp, stamp) == old.Stamp)) continue;
            latest[id] = new(stamp, updated, row.Text(7), row.Number(8), row.GetString(9));
        }
        foreach (var (id, record) in latest)
        {
            if (sink == null)
            {
                var counts = days.At(id.Time).Rows;
                if (!counts.TryGetValue(source, out var metrics)) counts[source] = metrics = [];
                metrics[id.Metric] = metrics.GetValueOrDefault(id.Metric) + 1;
                continue;
            }
            sink.Add(source, id.Metric, id.Time, $"{id.Metric} · {record.Content}", record.Stamp, new()
            {
                ["account"] = id.Account, ["sid"] = id.Sid, ["sport_key"] = id.SportKey, ["updated_at"] = record.Updated,
                ["zone_name"] = record.Zone, ["zone_offset"] = record.Offset, ["value"] = JsonNode.Parse(record.Content)
            });
        }
    }
}
