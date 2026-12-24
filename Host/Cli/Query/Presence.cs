using System.Text.Json.Nodes;
using Orisumi.Query;

namespace Orisumi.Cli;

internal sealed record AccompanyingFact(string Kind, FactRef Ref, long Start, string? App = null)
{
    internal static Interval<AccompanyingFact> Audio(Interval<AudioOutput> span) =>
        new(span.Start, span.End, new("audio_playing", span.Stamp!.Ref, span.Stamp.EffectiveAt,
            span.Value.App.Name is { Length: > 0 } name ? name : null));

    internal static Interval<AccompanyingFact> Agent(Interval<AgentTurn> turn) =>
        new(turn.Start, turn.End, new("agent_running", turn.Stamp!.Ref, turn.Start));

    internal static Interval<AccompanyingFact> InVR(Interval<VRChatQuery.Launch> game) =>
        new(game.Start, game.End, new("in_vr", game.Value.ModeRef!, game.Value.StartedAt));

    internal static readonly string[] Kinds = ["audio_playing", "agent_running", "in_vr"];
}

internal sealed record PresenceSpan(long Start, long End, string State, bool Estimated, FactStamp? Stamp,
    AccompanyingFact[] While, string[] Apps)
{
    internal JsonObject Data()
    {
        var data = new JsonObject { ["state"] = State };
        if (Estimated) data["estimated"] = true;
        if (While.Length > 0)
        {
            data["while"] = new JsonArray(While.Select(f => (JsonNode?)f.Kind).ToArray());
            data["while_refs"] = new JsonArray(While.Select(f => (JsonNode?)f.Ref.ToString()).ToArray());
            if (While[0].Kind == "audio_playing")
                data["while_apps"] = new JsonArray(Apps.Select(a => (JsonNode?)a).ToArray());
        }
        return data;
    }

    // Sweep all three sources together. One witness per kind, but retain every audible application.
    internal static List<PresenceSpan> Split(List<Interval<PresenceState>> presence, List<Interval<AccompanyingFact>> facts)
    {
        var result = new List<PresenceSpan>();
        var ordered = facts.OrderBy(f => f.Start).ToArray();
        var live = new List<Interval<AccompanyingFact>>();
        var i = 0;
        foreach (var span in presence)
        {
            var (state, estimated) = span.Value;
            if (state != "idle")
            {
                result.Add(new(span.Start, span.End, state, estimated, span.Stamp, [], []));
                continue;
            }
            for (var at = span.Start; at < span.End;)
            {
                while (i < ordered.Length && ordered[i].Start <= at) live.Add(ordered[i++]);
                live.RemoveAll(f => f.End <= at);
                var end = i < ordered.Length ? Math.Min(ordered[i].Start, span.End) : span.End;
                foreach (var f in live) end = Math.Min(end, f.End);
                var witnesses = AccompanyingFact.Kinds.Select(kind => live.Where(f => f.Value.Kind == kind)
                    .MaxBy(f => f.Value.Start)?.Value).OfType<AccompanyingFact>().ToArray();
                var apps = live.Select(f => f.Value.App).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToArray();
                if (at > span.Start && result[^1].While.SequenceEqual(witnesses) && result[^1].Apps.SequenceEqual(apps))
                    result[^1] = result[^1] with { End = end };
                else
                    result.Add(new(at, end, state, estimated, span.Stamp, witnesses, apps));
                at = end;
            }
        }
        return result;
    }
}
