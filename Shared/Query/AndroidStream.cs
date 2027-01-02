using Orisumi.Capture.Segments;

namespace Orisumi.Query;

// Reads the system's usage log. A quiet stretch inside a read counts as observed, so it only says that nothing changed.
internal sealed class AndroidStream(QueryRange range, Action<Interval<PresenceState>> addPresence,
    Action<Interval<ActivityWindow>> addWindow, Action<Interval<string>>? addTimeZone = null)
{
    // The usage log has no touches. An independent channel records them. In other apps the user may
    // still be reading, so only the supported default launcher (com.miui.home) becomes idle after silence.
    private const long Away = 5 * 60_000;
    private static bool IsHome(AppInfo app) => app.Id == "com.miui.home";

    private sealed record Use(long Run, long At, string Type, AppInfo App, string Activity, FactStamp Stamp);
    // Time the log was read for without a break. The state carries through all of it, across runs too.
    private sealed record Window(long Start, long End, HashSet<long> Runs);

    internal static long? CountTaps(FactStream stream, QueryRange range)
    {
        var count = SegmentRows.Read(stream.Paths, "SELECT count(*) FROM touch_press WHERE at >= $from AND at < $to",
            range.From, range.To).Sum(row => row.GetInt64(0));
        if (count > 0) return count;
        foreach (var group in stream.ContiguousGroups())
        {
            var context = SegmentFolder.LoadStreamContext(group.Paths, range.From, range.To);
            var turns = context.Channels.Where(channel => channel is { Name: "touch", Available: not null }).ToArray();
            for (var i = 0; i < turns.Length; i++)
            {
                if (turns[i].Available != 1) continue;
                var until = i + 1 < turns.Length && turns[i + 1].Run == turns[i].Run
                    ? turns[i + 1].At : context.Runs[turns[i].Run].End ?? long.MaxValue;
                if (Math.Max(range.From, group.EffectiveAt(turns[i].At)) < Math.Min(range.To, until)) return 0;
            }
        }
        return null;
    }

    internal void Read(FactStream stream)
    {
        // The same run and channel can be carried over a gap without the intervening usage events.
        foreach (var group in stream.ContiguousGroups()) ReadGroup(stream with { Paths = group.Paths }, group);
    }

    private void ReadGroup(FactStream stream, SegmentGroup group)
    {
        var context = SegmentFolder.LoadStreamContext(stream.Paths, long.MinValue, long.MaxValue);
        var windows = Windows(stream, context, group).Where(w => w.Start < range.To && w.End > range.From).ToArray();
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
                new(r.GetInt64(5), new("android", stream.Id, r.GetInt64(6)))))
            .OrderBy(u => u.At).ThenBy(u => u.Stamp.Ref.Seq).ToArray();
        foreach (var window in windows)
            ReadWindow(window, uses.Where(u => window.Runs.Contains(u.Run) && u.At >= window.Start && u.At < window.End).ToArray());
        if (addTimeZone != null)
            foreach (var span in ActivityQuery.TimeZones(stream.Paths, context, range)) addTimeZone(span);
    }

    private static List<Window> Windows(FactStream stream, StreamContext context, SegmentGroup group)
    {
        var windows = new List<Window>();
        foreach (var (id, run) in stream.Runs().OrderBy(r => r.Key))
        {
            // A run that never had access read nothing. One that lost it is only sure of what it read before.
            if (context.Channels.FirstOrDefault(c => c.Run == id && c is { Name: "usage", Available: 1 }) is not { } opened ||
                run.Confirmed is not long end) continue;
            var start = group.ReplayStart(opened.At, id, "usage", context.Coverage);
            foreach (var gap in context.Coverage.Where(c => c.Run == id &&
                         c is { Scope: "usage", Mode: "replay", End: not null, Evidence: "retention_uncertain" }))
            {
                // The system drops the oldest events first. From the first one that is left on, nothing is missing.
                var kept = SegmentRows.Read(stream.Paths, $"SELECT min(occurred_at) FROM usage WHERE run={id} AND occurred_at >= $from AND occurred_at < $to",
                    gap.Start, gap.End!.Value).Select(r => r.Number(0)).Min();
                if (start < gap.Start) Add(start, gap.Start, id);
                start = kept ?? group.EffectiveAt(gap.End.Value);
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

    private void ReadWindow(Window window, Use[] uses)
    {
        var at = window.Start;
        for (var i = 0; i <= uses.Length;)
        {
            // Nothing of the state before a boot outlives it.
            var next = Array.FindIndex(uses, i, u => u.Type == "STARTUP");
            var until = next < 0 ? uses.Length : next;
            ReadBoot(uses[i..until], at, next < 0 ? window.End : uses[next].At);
            if (next < 0) return;
            (at, i) = (uses[next].At, next + 1);
        }
    }

    private void ReadBoot(Use[] uses, long start, long end)
    {
        // The first change tells what was before it. Without any, an activity can only have come up on a screen that was on.
        var screen = uses.FirstOrDefault(u => u.Type is "SCREEN_ON" or "SCREEN_OFF" or "SHUTDOWN")?.Type is { } first ? first != "SCREEN_ON"
            : uses.Any(u => u.Type is "RESUMED" or "PAUSED" or "STOPPED") ? true : (bool?)null;
        var locked = uses.FirstOrDefault(u => u.Type is "LOCKED" or "UNLOCKED")?.Type == "UNLOCKED";
        var state = (Name: State(), Since: start, Stamp: (FactStamp?)null);
        // In the order they came up. Two apps share the screen in split view and with a floating window.
        var resumed = new List<Use>();
        var paused = new HashSet<(string?, string)>();
        (Use Use, long Since)? front = null;
        var last = (At: start, Stamp: (FactStamp?)null);
        foreach (var use in uses)
        {
            if (use.Type is "MEDIA_START" or "MEDIA_STOP") continue;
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

        void Presence(long to)
        {
            var from = Math.Max(state.Since, range.From);
            to = Math.Min(to, range.To);
            if (from < to) addPresence(new(from, to, new(state.Name), state.Stamp));
        }

        void Front(long to)
        {
            if (front is not { } shown) return;
            var from = Math.Max(shown.Since, range.From);
            to = Math.Min(to, range.To);
            if (from < to) addWindow(new(from, to, new(shown.Use.App, null), shown.Use.Stamp));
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
