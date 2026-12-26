using Orisumi.Capture.Segments;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class DayQuery
{
    internal static IEnumerable<DayDevice> Read(Store store, QueryRange range, bool overview = false)
    {
        var titles = TitleRules.Read(store);
        var host = HostIdentity.Read();
        var devices = FactDevice.Read(store).Select(facts => new DeviceDays(facts, facts.IsThisHost(host), range, overview))
            .ToDictionary(d => d.Facts.Key);
        foreach (var days in devices.Values) days.Read(titles);
        var facts = devices.Values.Select(d => d.Facts).ToArray();
        foreach (var (at, item, _) in SiteActivities.X(facts, range))
            devices[item.Device].At(at).Count("x", item.Kind);
        foreach (var (at, item, _) in SiteActivities.Bilibili(facts, range))
            devices[item.Device].At(at).Count("bilibili", item.Kind);

        var results = devices.Values.SelectMany(d => d.Results).ToList();
        foreach (var day in results.Where(d => d.HasDesktop).GroupBy(d => d.Day.Date))
            RemoteDesktop.Resolve(day.Select(d => d.Summary), deduct: true);
        return results;
    }
}

internal sealed class DeviceDays(FactDevice facts, bool thisHost, QueryRange range, bool overview)
{
    private readonly Dictionary<DateOnly, DayDevice> days = [];
    private readonly AgentWindows agents = new();
    private DayDevice? current;
    internal FactDevice Facts => facts;
    internal QueryRange Range => range;
    internal IEnumerable<DayDevice> Results => range is DayRange day ? [Get(day)] : days.Values;
    internal bool NeedsIdleFacts => ActivityQuery.HasDesktop(facts);

    internal DayDevice At(long at)
    {
        if (current == null || !current.Day.Contains(at))
            current = Get(range as DayRange ?? DayRange.At(range, at));
        return current;
    }

    private DayDevice Get(DayRange day)
    {
        if (!days.TryGetValue(day.Date, out var device))
            days.Add(day.Date, device = new(day, facts, thisHost, agents));
        return device;
    }

    internal void Accompany(Interval<AccompanyingFact> span) =>
        AddSpan(span, static (d, s) => d.Accompanying.Add(s));

    private void AddSpan<T>(Interval<T> span, Action<DayDevice, Interval<T>> add)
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

    internal void Read(TitleRules titles)
    {
        foreach (var (source, streams) in facts.Sources)
        {
            switch (source)
            {
                case "macos" or "windows":
                    foreach (var stream in streams) Desktop(source, stream, titles);
                    break;
                case "android":
                    var phone = new AndroidStream(range, State, Window, overview ? null : TimeZone);
                    foreach (var stream in streams) phone.Read(stream);
                    break;
                case "browser": Browser(streams, titles); break;
                case "claude" or "codex" or "antigravity" or "chatgpt": Agent(source, streams); break;
                case "vrchat": DayVRChat.Read(streams, this); break;
                case "valorant":
                    foreach (var (_, _, at, kind) in ValorantQuery.Entries(streams, range, null).Keys)
                        At(at).Count(source, kind);
                    break;
                case "xiaomi":
                    foreach (var (id, record) in XiaomiQuery.Latest(streams, range, null))
                        if (record.Time < range.To) At(record.Time).Count(source, id.Metric);
                    break;
            }
            foreach (var (axis, at, _) in GenericReader.Entries(source, streams, range, kind => !SourceTables.Interprets(source, kind)))
                At(at).Count(source, axis);
        }
    }

    private void State(Interval<PresenceState> span) => AddSpan(span, static (d, s) => d.Presence.Add(s));
    private void Window(Interval<ActivityWindow> span) => AddSpan(span, static (d, s) => Intervals.Append(d.Windows, s));
    private void TimeZone(Interval<string> span) => AddSpan(span, static (d, s) => d.TimeZones.Add(s.Value));

    private void Desktop(string source, FactStream stream, TitleRules titles)
    {
        foreach (var (at, key) in InputQuery.PressTimes(stream, range))
        {
            var device = At(at);
            if (key) device.KeyPresses++;
            else device.MousePresses++;
        }
        if (DesktopStream.Open(source, stream, range) is not { } reader) return;
        foreach (var span in reader.States(includeOutages: false)) State(span);
        if (!overview)
            foreach (var span in reader.TimeZones()) TimeZone(span);
        if (NeedsIdleFacts)
            foreach (var span in reader.Audio(playingOnly: true))
                if (!span.Value.RemoteClient) Accompany(AccompanyingFact.Audio(span));
        foreach (var span in reader.Windows(titles)) Window(span);
    }

    private void Browser(IReadOnlyList<FactStream> streams, TitleRules titles)
    {
        if (!overview)
            foreach (var span in BrowserQuery.Focus(streams, range, titles))
                AddSpan(span, static (d, s) => d.Tabs.Add(s));
        foreach (var visit in BrowserQuery.Visits(facts, range, streams, includeTitles: !overview))
        {
            var device = At(visit.At);
            device.VisitCount++;
            if (!overview) device.Visits.Add(visit);
        }
        foreach (var download in BrowserQuery.Downloads(facts.Key, range, streams))
        {
            var device = At(download.At);
            device.DownloadCount++;
            if (!overview) device.Downloads.Add(download);
        }
        foreach (var (at, bookmark, _) in BrowserQuery.Bookmarks(facts.Key, range, streams))
        {
            var device = At(at);
            if (bookmark.Kind == "bookmark_added") device.BookmarksAdded++;
            else device.BookmarksUsed++;
        }
    }

    private void Agent(string source, IReadOnlyList<FactStream> streams)
    {
        var metadata = new AgentMetadata();
        metadata.Read(source, [.. streams.Select(s => s.Paths)], folders: !overview);
        if (!overview) agents.Add(source, metadata);
        if (NeedsIdleFacts)
            foreach (var turn in AgentTurns.Read(source, streams, range, metadata))
                Accompany(AccompanyingFact.Agent(turn));
        var messages = SaidMessages.Lines(facts, source, streams, metadata, range, replies: false, agents: false);
        foreach (var session in AgentSessions.Read(source, streams, range, metadata, messages, overview))
            At(session.Start).Sessions.Add(session);
    }
}
