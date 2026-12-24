using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Query.Day;

namespace Orisumi.Query;

internal static class ValorantEvents
{
    private sealed record Occurrence(string Edition, string? Match, string? Party, string? Content, FactStamp Stamp);

    internal static void Read(string source, IReadOnlyList<FactStream> streams, DeviceDays days)
    {
        var sink = days.Events;
        if (sink?.Emits(source) == false) return;
        var entries = new Dictionary<(string Launch, long Line, long At, string Kind), Occurrence>();
        foreach (var stream in streams.OrderBy(s => s.Id, StringComparer.Ordinal))
        foreach (var row in SegmentRows.Read(stream.Paths, """
            SELECT seq,at,edition,launch,line,kind,logged_at,match_id,party_id,content
            FROM event WHERE logged_at >= $from AND logged_at < $to ORDER BY seq
            """, days.Range.From, days.Range.To))
        {
            var (edition, launch, line) = (row.GetString(2), row.GetString(3), row.GetInt64(4));
            var (kind, at) = (row.GetString(5), row.GetInt64(6));
            if (sink?.Wants(kind) == false) continue;
            var key = (launch, line, at, kind);
            var stamp = new FactStamp(row.GetInt64(1), new(source, stream.Id, row.GetInt64(0)));
            if (!entries.TryGetValue(key, out var prior) || stamp.At < prior.Stamp.At)
                entries[key] = new(edition, row.Text(7), row.Text(8), row.Text(9), stamp);
        }
        foreach (var ((launch, line, at, kind), entry) in entries)
        {
            if (sink == null)
            {
                var counts = days.At(at).Rows;
                if (!counts.TryGetValue(source, out var byKind)) counts[source] = byKind = [];
                byKind[kind] = byKind.GetValueOrDefault(kind) + 1;
                continue;
            }
            var content = entry.Content is { } text ? JsonNode.Parse(text)!.AsObject() : new JsonObject();
            if (kind == "match_ended")
            {
                var winner = content["winner"]?.GetValue<string>();
                var team = content["team"]?.GetValue<string>();
                content["result"] = content["completion"]?.GetValue<string>() == "VoteDraw" ? "draw" :
                    team is "red" or "blue" && winner is "red" or "blue" ? team == winner ? "win" : "loss" : null;
            }
            var summary = string.Join(" · ", new[] { entry.Edition, kind }.Concat(
                content.Where(p => p.Value != null).Select(p => p.Value!.ToString())));
            content["edition"] = entry.Edition;
            content["launch"] = launch;
            content["line"] = line;
            content["match_id"] = entry.Match;
            content["party_id"] = entry.Party;
            sink.Add(source, kind, at, summary, entry.Stamp, content);
        }
    }
}
