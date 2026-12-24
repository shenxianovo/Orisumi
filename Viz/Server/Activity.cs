using System.Text.Json.Serialization;
using Orisumi.Core;
using Orisumi.Query;
using static Orisumi.Viz.ViewRange;
using Span = (long Start, long End);

namespace Orisumi.Viz;

internal static class Activity
{
    // Tab changes split the replay into distinct windows, even when the app and title stay the same.
    private static DeviceActivity[] Devices(Store store, ViewRange view, bool detail) =>
        ActivityQuery.Read(store, view.Range, resolveRemote: true, includeTabs: detail).OrderBy(d => d.Device, StringComparer.Ordinal).ToArray();

    // Merge already ordered device streams. For equal timestamps device order breaks ties.
    private static IEnumerable<(DeviceActivity Device, Interval<T> Span)> Ordered<T>(
        DeviceActivity[] devices, Func<DeviceActivity, IReadOnlyList<Interval<T>>> select)
    {
        var queue = new PriorityQueue<(int Device, int Index), (long At, int Device)>();
        for (var i = 0; i < devices.Length; i++)
            if (select(devices[i]) is { Count: > 0 } list) queue.Enqueue((i, 0), (list[0].Start, i));
        while (queue.Count > 0)
        {
            var (i, index) = queue.Dequeue();
            var list = select(devices[i]);
            yield return (devices[i], list[index]);
            if (++index < list.Count) queue.Enqueue((i, index), (list[index].Start, i));
        }
    }

    private static string Key(AppInfo app) => (app.Id ?? app.Name ?? "").ToLowerInvariant();
    private static string Name(AppInfo app)
    {
        var name = app.Name ?? app.Id ?? "?";
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        const string suffix = "-Win64-Shipping";
        return name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? name[..^suffix.Length] : name;
    }

    private sealed record Window(string Device, string Name, bool Phone, long A, long B, string App, string Title,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Remote);

    internal static object Windows(Store store, ViewRange view) => Windows(Devices(store, view, true));

    private static object Windows(DeviceActivity[] devices) => new
    {
        presence = Ordered(devices, d => d.Presence).Select(x => new
        {
            x.Device.Device, phone = x.Device.Platform == "android", a = x.Span.Start, b = x.Span.End, state = x.Span.Value.Name
        }),
        attention = Ordered(devices, d => d.Windows).Select(x => new Window(x.Device.Device,
            x.Device.DeviceName ?? x.Device.Device, x.Device.Platform == "android", x.Span.Start, x.Span.End,
            Key(x.Span.Value.App), x.Span.Value.Title ?? "", x.Span.Value.RemoteDevice))
    };

    private sealed record Stay(long At, long Ms);
    private sealed record Deck(string App, bool Phone);
    private readonly record struct Piece(double A, double B, string App);
    private sealed class Screen(DeviceActivity device)
    {
        internal DeviceActivity Device => device;
        internal List<Piece> List { get; } = [];
        internal double Time(string? app = null) => List.Sum(f => app == null || f.App == app ? f.B - f.A : 0);
    }

    private sealed class Day(DateOnly date, long start, long end)
    {
        public DateOnly Date => date;
        public double[] Share { get; } = new double[Bins];
        public double ActiveMs { get; private set; }
        public double EstimatedMs { get; set; }
        public Dictionary<string, double> Apps { get; } = [];
        public Dictionary<string, double> UnsureApps { get; } = [];
        public Dictionary<string, Stay> Longest { get; } = [];
        public Dictionary<string, double>?[] Used { get; } = new Dictionary<string, double>?[Bins];
        public string?[] Fronts { get; } = new string?[Bins];
        public bool[] Held { get; } = new bool[Bins];
        public Deck[][] Others { get; } = new Deck[Bins][];
        public bool[] Unsure { get; } = new bool[Bins];

        internal readonly long Start = start;
        internal readonly double Size = (end - start) / (double)Bins;
        internal readonly bool[] Seated = new bool[Bins];
        internal readonly Dictionary<string, double>?[] Ahead = new Dictionary<string, double>?[Bins];
        internal readonly List<Screen>?[] Screens = new List<Screen>?[Bins];

        internal void Finish()
        {
            for (var i = 0; i < Bins; i++)
            {
                ActiveMs += Share[i];
                Share[i] = Math.Min(1, Share[i] / Size);
                var used = Used[i] ?? (Share[i] > 0 ? null : Ahead[i]);
                var front = used?.MaxBy(p => p.Value).Key;
                var decks = Decks(Screens[i], front, Size * 0.2);
                Fronts[i] = decks.Length > 0 && decks[0].App.Length > 0 ? decks[0].App : front;
                Held[i] = decks.Length > 0 ? decks[0].Phone : Share[i] > 0 && !Seated[i];
                Others[i] = decks.Length > 1 ? decks[1..] : [];
                Screens[i] = null;
                Ahead[i] = null;
            }
        }
    }

    private static void Add(Dictionary<string, double> sums, string name, double ms) =>
        sums[name] = sums.GetValueOrDefault(name) + ms;

    // On each secondary screen, count only the part simultaneous with the main screen.
    private static Deck[] Decks(List<Screen>? screens, string? front, double least)
    {
        if (screens == null) return [];
        var main = screens.MaxBy(s => (s.Time(front), s.Time()))!;
        var ground = new Deck(front ?? "", main.Device.Platform == "android");
        if (screens.Count == 1) return [ground];
        var others = new List<(Deck Deck, double Total)>();
        foreach (var screen in screens)
        {
            if (screen == main) continue;
            var sums = new Dictionary<string, double>();
            var i = 0;
            foreach (var f in screen.List)
            {
                while (i < main.List.Count && main.List[i].B <= f.A) i++;
                for (var j = i; j < main.List.Count && main.List[j].A < f.B; j++)
                    Add(sums, f.App, Math.Min(f.B, main.List[j].B) - Math.Max(f.A, main.List[j].A));
            }
            var total = sums.Values.Sum();
            if (total > least) others.Add((new(sums.MaxBy(p => p.Value).Key, screen.Device.Platform == "android"), total));
        }
        return others.OrderByDescending(x => x.Total).Select(x => x.Deck).Prepend(ground).OrderBy(d => d.Phone).ToArray();
    }

    private static List<Span> Presence(DeviceActivity device, string state, bool? estimated = null) =>
        device.Presence.Where(s => s.Value.Name == state && (estimated == null || s.Value.Estimated == estimated))
            .Select(s => (s.Start, s.End)).ToList();

    // Windows and presence are disjoint and in time order on each device.
    private static IEnumerable<(AppInfo App, long A, long B)> Both(IEnumerable<Interval<ForegroundWindow>> windows, List<Span> spans)
    {
        var i = 0;
        foreach (var w in windows)
        {
            if (string.IsNullOrEmpty(w.Value.App.Name) && string.IsNullOrEmpty(w.Value.App.Id)) continue;
            while (i < spans.Count && spans[i].End <= w.Start) i++;
            for (var j = i; j < spans.Count && spans[j].Start < w.End; j++)
                yield return (w.Value.App, Math.Max(w.Start, spans[j].Start), Math.Min(w.End, spans[j].End));
        }
    }

    internal static object Read(Store store, ViewRange view, IReadOnlyDictionary<string, string> known, bool detail)
    {
        var devices = Devices(store, view, detail);
        var days = view.Dates.Select(d => new Day(d, view.Start(d), view.Start(d.AddDays(1)))).ToArray();
        int Index(long ms) => view.DayAt(ms).DayNumber - view.First.DayNumber;

        void Cut(long a, long b, Action<Day, int, double, double> put)
        {
            for (var d = Index(a); d < days.Length && days[d].Start < b; d++)
            {
                var day = days[d];
                var at = (double)Math.Max(a, day.Start);
                for (var i = (int)((at - day.Start) / day.Size); i < Bins && at < b; i++)
                {
                    var stop = Math.Min(b, day.Start + (i + 1) * day.Size);
                    if (stop > at) put(day, i, stop - at, at);
                    at = stop;
                }
            }
        }

        var latest = new Dictionary<string, AppInfo>();
        foreach (var (_, window) in Ordered(devices, d => d.Windows))
        {
            var app = window.Value.App;
            var key = Key(app);
            if (!string.IsNullOrEmpty(app.Name) || !string.IsNullOrEmpty(app.Id) && !latest.ContainsKey(key))
                latest[key] = app;
        }
        // Resolve case on first use, but return the IDs in first-seen order.
        var resolved = new Dictionary<string, string>();
        var spelling = new Dictionary<string, string>();
        string Called(string key)
        {
            if (resolved.TryGetValue(key, out var found)) return found;
            var name = known.GetValueOrDefault(key) is { Length: > 0 } alias ? alias : Name(latest[key]);
            var lower = name.ToLowerInvariant();
            if (!spelling.TryGetValue(lower, out var saved)) spelling.Add(lower, saved = name);
            return resolved[key] = saved;
        }

        var active = devices.ToDictionary(d => d.Device, d => Presence(d, "active"));
        foreach (var (a, b) in Intervals.Union(active.Values.SelectMany(s => s)))
            Cut(a, b, (day, i, ms, _) => day.Share[i] += ms);
        foreach (var device in devices.Where(d => d.Platform != "android"))
            foreach (var (a, b) in active[device.Device]) Cut(a, b, (day, i, _, _) => day.Seated[i] = true);
        var estimated = Intervals.Union(devices.SelectMany(d => Presence(d, "active", true)));
        var observed = Intervals.Union(devices.SelectMany(d => Presence(d, "active", false)));
        foreach (var (a, b) in Intervals.Except(estimated, observed))
            Cut(a, b, (day, _, ms, _) => day.EstimatedMs += ms);

        var apps = new Dictionary<string, List<Span>>();
        void Put(string name, long a, long b)
        {
            if (!apps.TryGetValue(name, out var spans)) apps.Add(name, spans = []);
            spans.Add((a, b));
        }

        foreach (var device in devices)
        {
            var here = active[device.Device];
            foreach (var (app, a, b) in Both(device.Windows.Where(w => w.Value.RemoteDevice == null), here))
            {
                var name = Called(Key(app));
                Put(name, a, b);
                Cut(a, b, (day, i, ms, at) =>
                {
                    var screens = day.Screens[i] ??= [];
                    if (screens.Count == 0 || screens[^1].Device != device) screens.Add(new(device));
                    screens[^1].List.Add(new(at, at + ms, name));
                });
            }
            // Time spent controlling an active peer belongs to the peer. Keep the rest on the client.
            foreach (var group in device.Windows.Where(w => w.Value.RemoteDevice != null).GroupBy(w => w.Value.RemoteDevice!))
                foreach (var (app, a, b) in Both(group, Intervals.Except(here, active[group.Key]).ToList()))
                    Put(Called(Key(app)), a, b);
        }

        foreach (var (name, spans) in apps)
        {
            long start = 0, end = 0, total = 0;
            foreach (var (a, b) in Intervals.Union(spans))
            {
                Cut(a, b, (day, i, ms, _) =>
                {
                    Add(day.Used[i] ??= [], name, ms);
                    Add(day.Apps, name, ms);
                });
                // A short break keeps the same use going, but doesn't add to its duration.
                if (total == 0 || a - end >= 300_000) (start, total) = (a, 0);
                end = b;
                total += b - a;
                var longest = days[Index(start)].Longest;
                if (!longest.TryGetValue(name, out var previous) || total > previous.Ms) longest[name] = new(start, total);
            }
        }

        apps.Clear();
        foreach (var device in devices)
        {
            var unknown = Presence(device, "unknown");
            foreach (var (a, b) in unknown) Cut(a, b, (day, i, _, _) => day.Unsure[i] = true);
            foreach (var (app, a, b) in Both(device.Windows, unknown)) Put(Called(Key(app)), a, b);
        }
        foreach (var (name, spans) in apps)
            foreach (var (a, b) in Intervals.Union(spans))
                Cut(a, b, (day, i, ms, _) =>
                {
                    Add(day.Ahead[i] ??= [], name, ms);
                    Add(day.UnsureApps, name, ms);
                });

        foreach (var day in days) day.Finish();
        var names = latest.Keys.ToDictionary(key => key, Called);
        return detail && days.Length == 1 ? new { days, names, activity = Windows(devices) } : new { days, names };
    }
}
