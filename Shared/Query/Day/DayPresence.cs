using System.Text.Json.Nodes;

namespace Orisumi.Query.Day;

internal sealed record AccompanyingFact(string Kind, FactRef Ref, long Start, string? App)
{
    internal static readonly string[] Kinds = ["audio_playing", "agent_running", "in_vr"];
}

internal sealed record DayPresence(long Start, long End, string State, bool Estimated, FactStamp? Stamp,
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
    internal static List<DayPresence> Split(List<DaySpan<DayState>> presence, List<DaySpan<AccompanyingFact>> facts)
    {
        var result = new List<DayPresence>();
        var ordered = facts.OrderBy(f => f.Start).ToArray();
        var live = new List<DaySpan<AccompanyingFact>>();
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

internal static class RemoteDesktop
{
    internal static bool IsClient(DayApp app) => IsClient(app.Id);

    // Bundle IDs ignore case, and imported history has them in lower case.
    internal static bool IsClient(string? id) => id?.ToLowerInvariant() is
        "orchardscreen.exe" or "rfbdesk.exe" or "com.apple.screensharing" or "mstsc.exe";

    internal static void Resolve(IEnumerable<DaySummary> summaries)
    {
        var devices = summaries.OrderBy(s => s.Device.Key, StringComparer.Ordinal).ToArray();
        if (devices.Length < 2) return;
        // All activity can identify a peer. Only time not already deducted can offset a later device's activity.
        var eligible = devices.ToDictionary(d => d, d => d.ActiveSpans
            .Select(s => new DaySpan<bool>(s.Start, s.End, true)).ToList());
        foreach (var local in devices)
        {
            var clients = local.Attention.Select((a, index) => (a, index)).Where(c => IsClient(c.a.Value.App))
                .Select(c => new DaySpan<int>(c.a.Start, c.a.End, c.index)).ToArray();
            if (clients.Length == 0) continue;
            var longest = new Dictionary<int, long>();
            var overlaps = new List<DaySpan<bool>>();
            foreach (var other in devices)
            {
                if (other == local) continue;
                var durations = new Dictionary<int, long>();
                foreach (var (start, end, client, active) in DayTimeline.Align(clients, eligible[other]))
                {
                    if (client == null || active == null) continue;
                    durations[client.Value] = durations.GetValueOrDefault(client.Value) + end - start;
                    if (active.Value) overlaps.Add(new(start, end, true));
                }
                foreach (var (client, duration) in durations)
                    if (duration > longest.GetValueOrDefault(client))
                    {
                        longest[client] = duration;
                        local.Attention[client] = local.Attention[client] with { Remote = other.Device };
                    }
            }

            // Process in key order so mutually controlling devices keep one copy of the overlap.
            eligible[local].Clear();
            foreach (var (start, end, active, remote) in DayTimeline.Align(local.ActiveSpans,
                         DayTimeline.Overlay(overlaps, mergeEqualValues: true)))
            {
                if (active == null) continue;
                if (remote != null)
                {
                    local.Remote += end - start;
                    if (active.Value.Estimated) local.RemoteEstimated += end - start;
                }
                eligible[local].Add(new(start, end, remote == null));
            }
        }
    }
}
