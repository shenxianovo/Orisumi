using Orisumi.Cli.Day;
using Orisumi.Core;

namespace Orisumi.Cli;

internal delegate void SourceReader(string source, IReadOnlyList<FactStream> streams, DeviceDays days);

internal static class SourceReaders
{
    private static readonly Dictionary<string, SourceReader> Readers = new(StringComparer.Ordinal)
    {
        ["macos"] = DaySystem.Read,
        ["windows"] = DaySystem.Read,
        ["browser"] = DayBrowser.Read,
        ["claude"] = DayAgents.Read,
        ["codex"] = DayAgents.Read,
        ["antigravity"] = DayAgents.Read
    };

    internal static IEnumerable<DayDevice> Read(Store store, QueryRange range)
    {
        var titles = DayTitles.Read(store);
        var host = HostIdentity.Read();
        foreach (var facts in FactDevice.Read(store))
        {
            var days = new DeviceDays(facts, facts.Host.IsThisHost(host), range, titles);
            foreach (var (source, streams) in facts.Sources)
            {
                SourceReader reader = Readers.TryGetValue(source, out var registered) ? registered : GenericReader.Read;
                reader(source, streams, days);
            }
            foreach (var day in days.Results) yield return day;
        }
    }

    internal static IEnumerable<SourceInventory> Inventory(FactDevice device) =>
        device.Sources.Select(pair => GenericReader.Inventory(pair.Key, pair.Value));
}

// Each reader scans the full interval once. Split spans only after reconstructing their state.
internal sealed class DeviceDays(FactDevice facts, bool thisHost, QueryRange range, DayTitles titles)
{
    private readonly Dictionary<DateOnly, DayDevice> days = [];
    private DayDevice? current;
    internal QueryRange Range => range;
    internal DayTitles Titles => titles;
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

    internal void Split<T>(DaySpan<T> span, Action<DayDevice, DaySpan<T>> add)
    {
        var start = Math.Max(span.Start, range.From);
        var limit = Math.Min(span.End, range.To);
        while (start < limit)
        {
            var device = At(start);
            var end = Math.Min(limit, device.Day.To);
            add(device, span with { Start = start, End = end });
            start = end;
        }
    }
}
