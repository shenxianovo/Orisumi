using Orisumi.Capture.Segments;

namespace Orisumi.Query.Day;

// Reads the system's usage log. A quiet stretch inside a read counts as observed, so it only says that nothing changed.
internal static class DayPhone
{
    // The log has no touches. Only a home screen is sure to be left alone when nothing happens for as long as the
    // computers wait for input; in any other app someone may be reading.
    private const long Away = 5 * 60_000;
    private static bool IsHome(DayApp app) => app.Id == "com.miui.home";

    private sealed record Use(long Run, long At, string Type, DayApp App, string Activity, FactStamp Stamp);
    // Time the log was read for without a break. The state carries through all of it, across runs too.
    private sealed record Window(long Start, long End, HashSet<long> Runs);

    internal static void Read(string source, IReadOnlyList<FactStream> streams, DeviceDays days)
    {
        if (days.Events is { } events && !events.Wants("presence") && !events.Wants("attention")) return;
        foreach (var stream in streams) ReadStream(source, stream, days);
    }

    private static void ReadStream(string source, FactStream stream, DeviceDays days)
    {
        var range = days.Range;
        var context = SegmentFolder.LoadStreamContext(stream.Paths, long.MinValue, long.MaxValue);
        var windows = Windows(stream, context).Where(w => w.Start < range.To && w.End > range.From).ToArray();
        if (windows.Length == 0) return;
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in SegmentRows.Read(stream.Paths, "SELECT key,name FROM app WHERE name IS NOT NULL ORDER BY seq"))
            names[r.GetString(0)] = r.GetString(1);
        // Past the end of the range too: a change tells what was before it.
        var uses = SegmentRows.Read(stream.Paths, """
            SELECT run,occurred_at,type,package_name,activity,at,seq FROM usage WHERE occurred_at >= $from AND occurred_at < $to
            """, windows[0].Start, windows[^1].End)
            .Select(r => new Use(r.GetInt64(0), r.GetInt64(1), r.GetString(2),
                new(names.GetValueOrDefault(r.GetString(3)), r.GetString(3)), r.GetString(4),
                new(r.GetInt64(5), new(source, stream.Id, r.GetInt64(6)))))
            .OrderBy(u => u.At).ThenBy(u => u.Stamp.Ref.Seq).ToArray();
        foreach (var window in windows)
            ReadWindow(window, uses.Where(u => window.Runs.Contains(u.Run) && u.At >= window.Start && u.At < window.End).ToArray(), days);
        if (days.Events != null) return;
        foreach (var span in SegmentFolder.FoldField(stream.Paths, context, "system", "time_zone", range.From, range.To, (row, i) => row.Text(i), null, ""))
            if (span.Value is { Length: > 0 } zone)
                days.AddSpan(new DaySpan<string>(span.Start, span.End, zone), static (d, s) => d.TimeZones.Add(s.Value));
    }

    private static List<Window> Windows(FactStream stream, StreamContext context)
    {
        var windows = new List<Window>();
        foreach (var (id, run) in stream.Runs().OrderBy(r => r.Key))
        {
            // A run that never had access read nothing. One that lost it is only sure of what it read before.
            if (context.Channels.FirstOrDefault(c => c.Run == id && c is { Name: "usage", Available: 1 }) is not { } opened ||
                run.Confirmed is not long end) continue;
            var start = opened.At;
            foreach (var gap in context.Coverage.Where(c => c.Run == id && c is { Scope: "usage", Mode: "replay", End: not null }))
            {
                // An update of the app starts another run, and the log covers the time between the two.
                if (gap.Evidence == "complete") start = Math.Min(start, gap.Start);
                if (gap.Evidence != "retention_uncertain") continue;
                // The system drops the oldest events first. From the first one that is left on, nothing is missing.
                var kept = SegmentRows.Read(stream.Paths, $"SELECT min(occurred_at) FROM usage WHERE run={id} AND occurred_at >= $from AND occurred_at < $to",
                    gap.Start, gap.End!.Value).Select(r => r.Number(0)).Min() ?? gap.End.Value;
                if (start < gap.Start) Add(start, gap.Start, id);
                start = kept;
            }
            Add(start, end, id);
        }
        return windows;

        void Add(long start, long end, long run)
        {
            // Set back, the clock runs through the same hours again: the later reading of them holds.
            while (windows.Count > 0 && windows[^1].Start >= start) windows.RemoveAt(windows.Count - 1);
            if (windows.Count > 0 && windows[^1].End > start) windows[^1] = windows[^1] with { End = start };
            else if (windows.Count > 0 && windows[^1].End == start)
            {
                windows[^1].Runs.Add(run);
                windows[^1] = windows[^1] with { End = Math.Max(start, end) };
                return;
            }
            if (start < end) windows.Add(new(start, end, [run]));
        }
    }

    private static void ReadWindow(Window window, Use[] uses, DeviceDays days)
    {
        var at = window.Start;
        for (var i = 0; i <= uses.Length;)
        {
            // Nothing of the state before a boot outlives it.
            var next = Array.FindIndex(uses, i, u => u.Type == "STARTUP");
            var until = next < 0 ? uses.Length : next;
            ReadBoot(uses[i..until], at, next < 0 ? window.End : uses[next].At, days);
            if (next < 0) return;
            (at, i) = (uses[next].At, next + 1);
        }
    }

    private static void ReadBoot(Use[] uses, long start, long end, DeviceDays days)
    {
        // The first change tells what was before it. Without any, an activity can only have come up on a screen that was on.
        var screen = uses.FirstOrDefault(u => u.Type is "SCREEN_ON" or "SCREEN_OFF" or "SHUTDOWN")?.Type is { } first ? first != "SCREEN_ON"
            : uses.Length > 0 ? true : (bool?)null;
        var locked = uses.FirstOrDefault(u => u.Type is "LOCKED" or "UNLOCKED")?.Type == "UNLOCKED";
        var state = (Name: State(), Since: start, Stamp: (FactStamp?)null);
        // In the order they came up. Two apps share the screen in split view and with a floating window.
        var resumed = new List<Use>();
        var paused = new HashSet<(string?, string)>();
        (Use Use, long Since)? front = null;
        var last = (At: start, Stamp: (FactStamp?)null);
        foreach (var use in uses)
        {
            Rest(use.At);
            last = (use.At, use.Stamp);
            var key = (use.App.Id, use.Activity);
            switch (use.Type)
            {
                case "SCREEN_ON": screen = true; break;
                case "SCREEN_OFF" or "SHUTDOWN": screen = false; break;
                case "LOCKED": locked = true; break;
                case "UNLOCKED": locked = false; break;
                case "RESUMED":
                    resumed.RemoveAll(u => (u.App.Id, u.Activity) == key);
                    resumed.Add(use);
                    Show(use, use.At);
                    break;
                case "PAUSED":
                    // It stays in view until another one takes its place.
                    resumed.RemoveAll(u => (u.App.Id, u.Activity) == key);
                    paused.Add(key);
                    break;
                case "STOPPED":
                    // An activity can open another one of its own class, and is then stopped after that has come up.
                    if (paused.Remove(key) && resumed.Any(u => (u.App.Id, u.Activity) == key)) break;
                    resumed.RemoveAll(u => (u.App.Id, u.Activity) == key);
                    if (resumed.Count > 0 && front?.Use is { } gone && (gone.App.Id, gone.Activity) == key) Show(resumed[^1], use.At);
                    break;
            }
            if (State() == state.Name) continue;
            Presence(use.At);
            state = (State(), use.At, use.Stamp);
        }
        Rest(end);
        Presence(end);
        Front(end);

        string State() => screen switch { null => "unknown", false => "screen_off", true => locked ? "locked" : "active" };

        void Rest(long to)
        {
            var away = last.At + Away;
            if (state.Name != "active" || front is not { } shown || !IsHome(shown.Use.App) || to <= away) return;
            Presence(away);
            state = ("idle", away, last.Stamp);
        }

        void Presence(long to) => days.AddSpan(new DaySpan<DayState>(state.Since, to, new(state.Name), state.Stamp), static (d, s) => d.Presence.Add(s));

        void Front(long to)
        {
            if (front is { } shown)
                days.AddSpan(new DaySpan<DayWindow>(shown.Since, to, new(shown.Use.App, null), shown.Use.Stamp), static (d, s) => DayTimeline.Append(d.Windows, s));
        }

        void Show(Use use, long since)
        {
            if (front is { } shown && shown.Use.App == use.App)
            {
                front = (use with { Stamp = shown.Use.Stamp }, shown.Since);
                return;
            }
            Front(since);
            front = (use, since);
        }
    }
}
