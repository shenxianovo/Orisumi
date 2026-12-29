using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class SourceEvents
{
    internal static void Valorant(IReadOnlyList<FactStream> streams, EventSink sink)
    {
        foreach (var ((launch, line, at, kind), entry) in ValorantQuery.Entries(streams, sink.Range, sink.Wants))
        {
            var content = ValorantQuery.Parse(entry, kind);
            var summary = string.Join(" · ", new[] { entry.Edition, kind }.Concat(
                content.Where(p => p.Value != null).Select(p => p.Value!.ToString())));
            content["edition"] = entry.Edition;
            content["launch"] = launch;
            content["line"] = line;
            content["match_id"] = entry.Match;
            content["party_id"] = entry.Party;
            sink.Add("valorant", kind, at, summary, entry.Stamp, content);
        }
    }

    internal static void Xiaomi(IReadOnlyList<FactStream> streams, EventSink sink)
    {
        foreach (var (id, record) in XiaomiQuery.Latest(streams, sink.Range, sink.Wants))
        {
            var value = JsonNode.Parse(record.Content);
            var data = new JsonObject
            {
                ["account"] = id.Account, ["sid"] = id.Sid, ["sport_key"] = id.SportKey,
                ["updated_at"] = record.Updated is long updated ? sink.Range.Format(updated) : null,
                ["zone_name"] = record.Zone, ["zone_offset"] = record.Offset, ["value"] = value
            };
            var (at, end) = (record.Time, (long?)null);
            if (id.Metric == "sleep" && XiaomiQuery.SleepBounds(value) is { } sleep)
            {
                (at, end) = (Math.Max(sleep.Start, sink.Range.From), Math.Min(sleep.End, sink.Range.To));
                if (at >= end) continue;
                // The whole night, also where the range cuts it.
                var stages = new JsonArray();
                foreach (var stage in XiaomiQuery.Stages(value))
                    stages.Add((JsonNode)new JsonObject
                    {
                        ["at"] = sink.Range.Format(stage.Start), ["end"] = sink.Range.Format(stage.End), ["stage"] = stage.Value
                    });
                data["stages"] = stages;
            }
            else if (at >= sink.Range.To) continue;
            sink.Add("xiaomi", id.Metric, at, $"{id.Metric} · {record.Content}", record.Stamp, data, end);
        }
    }

}
