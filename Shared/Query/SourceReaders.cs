using Orisumi.Capture.Segments;
using Orisumi.Core;
using Orisumi.Query.Day;

namespace Orisumi.Query;

internal delegate void SourceReader(string source, IReadOnlyList<FactStream> streams, DeviceDays days);

internal static class SourceReaders
{
    // Reads lists the tables replaced by derived entries. Supplemental inputs such as audio_session
    // and turn retain their generic counts and opt-in raw events.
    private sealed record Registered(SourceReader? Read, string[] Reads, Action<SiteFacts>? AcrossDevices = null);

    private static readonly string[] Desktop = ["system", "window", "focus", "process", "key_press", "mouse_press"];

    private static readonly Dictionary<string, Registered> Readers = new(StringComparer.Ordinal)
    {
        ["macos"] = new(DaySystem.Read, Desktop),
        ["windows"] = new(DaySystem.Read, Desktop),
        ["android"] = new(DayPhone.Read, ["app", "system"]),
        ["browser"] = new(DayBrowser.Read, ["visit", "page", "download", "bookmark", "tab", "window", "browser"]),
        ["claude"] = new(DayAgents.Read, ["event", "session"]),
        ["codex"] = new(DayAgents.Read, ["item", "thread"]),
        ["antigravity"] = new(DayAgents.Read, ["step", "conversation"]),
        ["vrchat"] = new(DayVRChat.Read, ["launch", "event"]),
        ["valorant"] = new(ValorantEvents.Read, ["event"]),
        ["xiaomi"] = new(XiaomiSamples.Read, ["sample"]),
        ["x"] = new(null, ["tweet", "user", "engagement", "inbox_message", "folder_item"], XEvents.Read),
        ["bilibili"] = new(null, ["media", "part", "user", "history_item", "engagement", "folder_item", "comment", "inbox_message"], BilibiliEvents.Read)
    };

    internal static bool Interprets(string source, string table) =>
        Readers.TryGetValue(source, out var registered) && registered.Reads.Contains(table);

    internal static bool HasDesktop(FactDevice facts) =>
        Readers.GetValueOrDefault(facts.Platform)?.Read == DaySystem.Read && facts.Sources.ContainsKey(facts.Platform);

    // A phone tells whether its screen was in use, and what was on it, but takes no part in remote control, and nothing accompanies its idle time.
    private static bool HasPresence(FactDevice facts) => HasDesktop(facts) || facts.IsPhone && facts.Sources.ContainsKey(facts.Platform);

    private static void Scan(DeviceDays days)
    {
        foreach (var (source, streams) in days.Facts.Sources)
        {
            if (!Readers.TryGetValue(source, out var registered))
            {
                if (days.Events?.Emits(source) != false) GenericReader.Read(source, streams, days);
                continue;
            }
            registered.Read?.Invoke(source, streams, days);
            // events lists these rows only when --kind names them: usage and turn rows would double the default output.
            if (days.Events is not { } events || events.NamesAny(registered.Reads))
                GenericReader.Read(source, streams, days, kind => !registered.Reads.Contains(kind));
        }
    }

    private static void Merge(List<DeviceDays> devices)
    {
        foreach (var (source, reader) in Readers)
        {
            if (reader.AcrossDevices == null) continue;
            var inputs = devices.Where(d => d.Facts.Sources.ContainsKey(source) && d.Events?.Emits(source) != false).ToArray();
            if (inputs.Length > 0) reader.AcrossDevices(new(source, inputs));
        }
    }

    internal static IEnumerable<DayDevice> Read(Store store, QueryRange range)
    {
        var titles = DayTitles.Read(store);
        var host = HostIdentity.Read();
        var devices = new List<DeviceDays>();
        foreach (var facts in FactDevice.Read(store))
        {
            var days = new DeviceDays(facts, facts.IsThisHost(host), range, titles);
            Scan(days);
            devices.Add(days);
        }
        Merge(devices);
        var results = devices.SelectMany(d => d.Results).ToList();
        foreach (var day in results.Where(d => d.HasDesktop).GroupBy(d => d.Day.Date))
            RemoteDesktop.Resolve(day.Select(d => d.Summary));
        return results;
    }

    internal static IEnumerable<EventEntry> Events(Store store, QueryRange range, string[] sources, string[] kinds, string? match)
    {
        if (range.From >= range.To) yield break;
        var titles = new Lazy<DayTitles>(() => DayTitles.Read(store));
        // Source filters restrict output. Browser visits also need site syncs, desktop entries need tabs and peer activity.
        var opened = sources.ToList();
        if (sources.Contains("browser") && (kinds.Length == 0 || kinds.Contains("visit"))) opened.AddRange(["x", "bilibili"]);
        if (sources.Any(s => Readers.GetValueOrDefault(s)?.Read == DaySystem.Read))
        {
            if (kinds.Length == 0 || kinds.Contains("attention")) opened.AddRange(["browser", "macos", "windows", "claude", "codex", "antigravity"]);
            if (kinds.Length == 0 || kinds.Contains("presence")) opened.AddRange(["claude", "codex", "antigravity", "vrchat"]);
        }
        var devices = new List<DeviceDays>();
        var timelines = new List<(DesktopTimeline Timeline, EventSink Events, DaySummary Summary)>();
        foreach (var facts in FactDevice.Read(store, [.. opened]))
        {
            var events = new EventSink(facts, sources, kinds, match);
            var present = HasPresence(facts);
            var attention = present && events.Emits(facts.Platform) && events.Wants("attention");
            var days = new DeviceDays(facts, false, range, attention ? titles.Value : null, events);
            devices.Add(days);
            Scan(days);
            if (present && days.Timeline is { } timeline && (events.Wants("presence") || events.Wants("attention")))
                timelines.Add((timeline, events, timeline.Summarize(range, attention)));
        }
        Merge(devices);
        RemoteDesktop.Resolve(timelines.Select(d => d.Summary).Where(s => !s.Device.IsPhone));
        foreach (var (timeline, events, summary) in timelines)
            if (events.Emits(summary.Device.Platform)) timeline.Emit(events, summary);
        foreach (var device in devices)
        foreach (var entry in device.Events!.Entries) yield return entry;
    }

    internal static IEnumerable<SourceInventory> Inventory(FactDevice device) =>
        device.Sources.Select(pair => GenericReader.Inventory(pair.Key, pair.Value));
}

// Events keep a continuous desktop timeline. Sessions always group by local day.
internal sealed class DeviceDays(FactDevice facts, bool thisHost, QueryRange range, DayTitles? titles, EventSink? events = null)
{
    private readonly Dictionary<DateOnly, DayDevice> days = [];
    private DayDevice? current;
    internal FactDevice Facts => facts;
    internal QueryRange Range => range;
    internal DayTitles? AttentionTitles => titles;
    internal EventSink? Events => events;
    internal AgentWindows AgentWindows { get; } = new();
    internal DesktopTimeline? Timeline => field ??= events == null ? null : new(facts, AgentWindows);
    internal IEnumerable<DayDevice> Results => range is DayRange day ? [Get(day)] : days.Values;

    internal bool NeedsIdleFacts => SourceReaders.HasDesktop(facts) &&
        (events == null || events.Emits(facts.Platform) && events.Wants("presence"));

    internal void Accompany(long start, long end, string kind, FactRef reference, string? app = null, long? originalStart = null) =>
        AddSpan(new DaySpan<AccompanyingFact>(start, end, new(kind, reference, originalStart ?? start, app)), static (d, s) => d.Accompanying.Add(s));

    internal DayDevice At(long at)
    {
        if (current == null || !current.Day.Contains(at))
            current = Get(range as DayRange ?? range.DayAt(at));
        return current;
    }

    private DayDevice Get(DayRange day)
    {
        if (!days.TryGetValue(day.Date, out var device))
            days.Add(day.Date, device = new(day, facts, thisHost, AgentWindows));
        return device;
    }

    internal void AddSpan<T>(DaySpan<T> span, Action<DesktopTimeline, DaySpan<T>> add)
    {
        var start = Math.Max(span.Start, range.From);
        var limit = Math.Min(span.End, range.To);
        if (Timeline != null)
        {
            if (start < limit) add(Timeline, span with { Start = start, End = limit });
            return;
        }
        while (start < limit)
        {
            var device = At(start);
            var end = Math.Min(limit, device.Day.To);
            add(device.Desktop, span with { Start = start, End = end });
            start = end;
        }
    }
}
