using Orisumi.Cli.Day;
using Orisumi.Core;

namespace Orisumi.Cli;

internal delegate void SourceReader(string source, IReadOnlyList<FactStream> streams, DeviceDays days);

internal static class SourceReaders
{
    // Reads lists the tables a reader turns into spans and entries. The rest go through the generic reader,
    // so a table the reader does not know never disappears from the output.
    private sealed record Registered(SourceReader Read, string[] Reads);

    private static readonly string[] Desktop = ["system", "window", "focus", "process", "key_press", "mouse_press"];

    private static readonly Dictionary<string, Registered> Readers = new(StringComparer.Ordinal)
    {
        ["macos"] = new(DaySystem.Read, Desktop),
        ["windows"] = new(DaySystem.Read, Desktop),
        ["browser"] = new(DayBrowser.Read, ["visit", "page", "download", "bookmark", "tab", "window", "browser"]),
        ["claude"] = new(DayAgents.Read, ["event", "session"]),
        ["codex"] = new(DayAgents.Read, ["item", "thread"]),
        ["antigravity"] = new(DayAgents.Read, ["step", "conversation"]),
        ["vrchat"] = new(DayVRChat.Read, ["launch", "event"])
    };

    private static void Scan(DeviceDays days)
    {
        foreach (var (source, streams) in days.Facts.Sources)
        {
            if (!Readers.TryGetValue(source, out var registered))
            {
                GenericReader.Read(source, streams, days);
                continue;
            }
            registered.Read(source, streams, days);
            // events lists these rows only when --kind names them: usage and turn rows would double the default output.
            if (days.Events is not { } events || events.NamesAny(registered.Reads))
                GenericReader.Read(source, streams, days, kind => !registered.Reads.Contains(kind));
        }
    }

    internal static IEnumerable<DayDevice> Read(Store store, QueryRange range)
    {
        var titles = DayTitles.Read(store);
        var host = HostIdentity.Read();
        foreach (var facts in FactDevice.Read(store))
        {
            var days = new DeviceDays(facts, facts.Host.IsThisHost(host), range, titles);
            Scan(days);
            foreach (var day in days.Results) yield return day;
        }
    }

    internal static IEnumerable<EventEntry> Events(Store store, QueryRange range, string[] sources, string[] kinds, string? match)
    {
        if (range.From >= range.To) yield break;
        var titles = new Lazy<DayTitles>(() => DayTitles.Read(store));
        // Desktop attention shows the focused Chrome tab, so read browser tabs even when --source leaves browser out.
        var desktopSelected = sources.Any(s => Readers.GetValueOrDefault(s)?.Read == DaySystem.Read);
        string[] opened = desktopSelected && (kinds.Length == 0 || kinds.Contains("attention")) ? [.. sources, "browser"] : sources;
        foreach (var facts in FactDevice.Read(store, opened))
        {
            var events = new EventSink(facts, sources, kinds, match);
            // A device without a desktop stream has no presence to report, not a range-long unobserved span.
            var desktop = facts.Sources.ContainsKey(facts.Platform) && (sources.Length == 0 || sources.Contains(facts.Platform));
            var attention = desktop && events.Wants("attention");
            var days = new DeviceDays(facts, false, range, attention ? titles.Value : null, events);
            Scan(days);
            // Window and tab state come from different readers and must be aligned after both scans.
            if (desktop) days.Timeline?.Emit(events, range);
            foreach (var entry in events.Entries) yield return entry;
        }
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
    internal DesktopTimeline? Timeline { get; } = events == null ? null : new(facts);
    internal IEnumerable<DayDevice> Results => range is DayRange day ? [Get(day)] : days.Values;

    internal DayDevice At(long at)
    {
        if (current == null || !current.Day.Contains(at))
            current = Get(range as DayRange ?? range.DayAt(at));
        return current;
    }

    private DayDevice Get(DayRange day)
    {
        if (!days.TryGetValue(day.Date, out var device))
            days.Add(day.Date, device = new(day, facts, thisHost));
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
