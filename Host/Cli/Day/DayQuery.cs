using Orisumi.Capture.Segments;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli;

internal sealed record DayReport(List<DayDevice> Devices, List<DayAccount> Accounts, string[] Missing);

internal sealed class DayAccount(DayRange day, string source, string? account)
{
    internal DayRange Day => day;
    internal string Source => source;
    internal string? Account => account;
    internal Dictionary<string, long> Rows { get; } = [];
    internal List<DaySession> Sessions { get; } = [];
    internal void Count(string kind) => Rows[kind] = Rows.GetValueOrDefault(kind) + 1;
}

internal static class DayQuery
{
    internal static DayReport Read(Store store, QueryRange range, bool overview = false)
    {
        var titles = TitleRules.Read(store);
        var host = HostIdentity.Read();
        var devices = FactDevice.Read(store).Select(facts => new DeviceDays(facts, facts.IsThisHost(host), range, overview))
            .ToDictionary(d => d.Facts.Key);
        foreach (var days in devices.Values) days.Read(titles);
        var facts = devices.Values.Select(d => d.Facts).ToArray();
        var accounts = new Dictionary<(DateOnly, string, string?), DayAccount>();
        DayAccount AccountAt(long at, string source, string? id)
        {
            var key = (range.DateAt(at), source, id);
            if (!accounts.TryGetValue(key, out var account))
                accounts.Add(key, account = new(range as DayRange ?? DayRange.At(range, at), source, id));
            return account;
        }

        void Site(long at, string source, string? device, string? account, string kind)
        {
            if (device != null) devices[device].At(at).Count(source, kind);
            else AccountAt(at, source, account).Count(kind);
        }
        foreach (var (at, item, _) in SiteActivities.X(facts, range))
            Site(at, SourceTables.X, item.Device, item.Account, item.Kind);
        foreach (var (at, item, _) in SiteActivities.Bilibili(facts, range))
            Site(at, SourceTables.Bilibili, item.Device, item.Account, item.Kind);
        foreach (var (id, record) in XiaomiQuery.Latest(FactDevice.Streams(facts, SourceTables.Xiaomi), range, null))
            if (range.Contains(record.Time)) AccountAt(record.Time, SourceTables.Xiaomi, id.Account).Count(id.Metric);
        foreach (var (source, chats) in AgentQuery.SharedGroups(facts))
        {
            var byStream = FactDevice.ByStream(facts);
            var metadata = new AgentMetadata();
            metadata.Read(source, [.. chats.Select(s => s.Paths)], folders: !overview);
            var messages = SaidMessages.Lines(null, source, chats, metadata, range, replies: true, agents: false).ToArray();
            foreach (var line in messages) AccountAt(line.Message.At, source, null).Count("message");
            foreach (var session in AgentSessions.Read(source, chats, range, metadata, messages, overview))
            {
                var account = AccountAt(session.Start, source, null);
                account.Sessions.Add(overview ? session : session with { ObservedBy = Observer.Resolve(session.First, byStream) });
                account.Count("session");
            }
        }

        var results = devices.Values.SelectMany(d => d.Results).ToList();
        foreach (var day in results.Where(d => d.HasDesktop).GroupBy(d => d.Day.Date))
            RemoteDesktop.Resolve(day.Select(d => d.Summary), deduct: true);
        var missing = (from hostFacts in facts
                       from source in hostFacts.Sources
                       from stream in source.Value
                       from gap in stream.Missing
                       select $"{source.Key}/{stream.Id}/{gap}").Order(StringComparer.Ordinal).ToArray();
        return new(results, [.. accounts.Values], missing);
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
            if (SourceTables.IsShared(source))
            {
                if (!overview && source == SourceTables.ChatGpt) agents.AddChatGpt(streams);
                if (SourceTables.HasBehaviorDevice(source, "playback"))
                    foreach (var stream in streams)
                    foreach (var row in SegmentRows.Read(stream.Paths,
                        "SELECT started_at FROM playback WHERE started_at >= $from AND started_at < $to", range.From, range.To))
                        At(row.GetInt64(0)).Count(source, "playback");
                continue;
            }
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
                case var agent when AgentQuery.LocalSources.Contains(agent): Agent(agent, streams); break;
                case "vrchat": DayVRChat.Read(streams, this); break;
                case "valorant":
                    foreach (var (_, _, at, kind) in ValorantQuery.Entries(streams, range, null).Keys)
                        At(at).Count(source, kind);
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
