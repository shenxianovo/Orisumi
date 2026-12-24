using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

public static class ValorantQuery
{
    internal sealed record Occurrence(string Edition, string? Match, string? Party, string? Content, FactStamp Stamp);

    public sealed record GameEvent(string Device, string Edition, string Launch, long Line, string Kind, string? Match,
        string? Party, string? Map, string? Mode, string? Agent, int? Round, string? Result);

    public static IEnumerable<Event<GameEvent>> Read(Store store, QueryRange range, params string[] kinds)
    {
        if (range.From >= range.To) yield break;
        foreach (var device in FactDevice.Read(store, ["valorant"]))
        foreach (var ((launch, line, at, kind), entry) in Entries(device.Sources["valorant"], range, kinds.Length == 0 ? null : kinds.Contains))
        {
            var content = Parse(entry, kind);
            string? Text(string key) => content[key]?.GetValue<string>();
            yield return new(at, new(device.Key, entry.Edition, launch, line, kind, entry.Match, entry.Party,
                Text("map"), Text("mode"), Text("agent"), content["round"]?.GetValue<int>(), Text("result")), entry.Stamp);
        }
    }

    internal static Dictionary<(string Launch, long Line, long At, string Kind), Occurrence> Entries(
        IReadOnlyList<FactStream> streams, QueryRange range, Func<string, bool>? wants)
    {
        var entries = new Dictionary<(string Launch, long Line, long At, string Kind), Occurrence>();
        foreach (var stream in streams.OrderBy(s => s.Id, StringComparer.Ordinal))
        foreach (var row in SegmentRows.Read(stream.Paths, """
            SELECT seq,at,edition,launch,line,kind,logged_at,match_id,party_id,content
            FROM event WHERE logged_at >= $from AND logged_at < $to ORDER BY seq
            """, range.From, range.To))
        {
            var (edition, launch, line) = (row.GetString(2), row.GetString(3), row.GetInt64(4));
            var (kind, at) = (row.GetString(5), row.GetInt64(6));
            if (wants?.Invoke(kind) == false) continue;
            var key = (launch, line, at, kind);
            var stamp = new FactStamp(row.GetInt64(1), new("valorant", stream.Id, row.GetInt64(0)));
            if (!entries.TryGetValue(key, out var prior) || stamp.At < prior.Stamp.At)
                entries[key] = new(edition, row.Text(7), row.Text(8), row.Text(9), stamp);
        }
        return entries;
    }

    internal static JsonObject Parse(Occurrence entry, string kind)
    {
        var content = entry.Content is { } text ? JsonNode.Parse(text)!.AsObject() : new JsonObject();
        if (kind == "match_ended")
        {
            var winner = content["winner"]?.GetValue<string>();
            var team = content["team"]?.GetValue<string>();
            content["result"] = content["completion"]?.GetValue<string>() == "VoteDraw" ? "draw" :
                team is "red" or "blue" && winner is "red" or "blue" ? team == winner ? "win" : "loss" : null;
        }
        return content;
    }
}
