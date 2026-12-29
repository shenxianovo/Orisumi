namespace Orisumi.Query;

internal static class RemoteDesktop
{
    internal static bool IsClient(AppInfo app) => IsClient(app.Id);

    // Bundle IDs ignore case, and imported history has them in lower case.
    internal static bool IsClient(string? id) => id?.ToLowerInvariant() is
        "orchardscreen.exe" or "rfbdesk.exe" or "com.apple.screensharing" or "mstsc.exe";

    internal static void Resolve(IEnumerable<ActivitySummary> summaries)
    {
        var devices = summaries.OrderBy(s => s.Device.Key, StringComparer.Ordinal).ToArray();
        if (devices.Length < 2) return;
        // All activity can identify a peer. Only time not already deducted can offset a later device's activity.
        var eligible = devices.ToDictionary(d => d, d => d.ActiveSpans
            .Select(s => new Interval<bool>(s.Start, s.End, true)).ToList());
        foreach (var local in devices)
        {
            var clients = local.Attention.Select((a, index) => (a, index)).Where(c => IsClient(c.a.Value.App))
                .Select(c => new Interval<int>(c.a.Start, c.a.End, c.index)).ToArray();
            if (clients.Length == 0) continue;
            var longest = new Dictionary<int, long>();
            var overlaps = new List<Interval<bool>>();
            foreach (var other in devices)
            {
                if (other == local) continue;
                var durations = new Dictionary<int, long>();
                foreach (var (start, end, client, active) in Intervals.Align(clients, eligible[other]))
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
            foreach (var (start, end, active, remote) in Intervals.Align(local.ActiveSpans,
                         Intervals.Overlay(overlaps, mergeEqualValues: true)))
            {
                if (active == null) continue;
                if (remote != null) local.DeductedSpans.Add(new(start, end, active.Value));
                eligible[local].Add(new(start, end, remote == null));
            }
            foreach (var (start, end, client, deducted) in Intervals.Align(clients, local.DeductedSpans))
            {
                if (client == null || deducted == null) continue;
                var span = local.Attention[client.Value];
                var duration = end - start;
                local.Attention[client.Value] = span with { Active = span.Active - duration, Deducted = span.Deducted + duration };
            }
        }
    }
}
