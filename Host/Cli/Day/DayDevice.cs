using Orisumi.Capture.Segments;
using Orisumi.Query;

namespace Orisumi.Cli;

internal sealed record DayAppTotal(AppInfo App, long Foreground, long Active, long Remote);
internal sealed record DayTitleTotal(AppInfo App, string? Title, long Foreground, long Active, long Remote);

internal sealed class DaySummary(FactDevice device, List<Interval<PresenceState>> states, List<AttentionSpan> attention,
    List<Interval<AccompanyingFact>> facts) : ActivitySummary(device, states, attention)
{
    internal List<PresenceSpan> Presence => field ??= PresenceSpan.Split(States, facts);
    internal long Observed { get; } = states.Where(s => s.Value.Name != "unobserved").Sum(s => s.End - s.Start);
    // Neither active nor idle could be told: no input was captured, or the detection was unavailable.
    internal long Unknown { get; } = states.Where(s => s.Value.Name == "unknown").Sum(s => s.End - s.Start);
    internal long Active => ActiveSpans.Sum(s => s.End - s.Start) - Remote;
    // The part of Active that rests on an estimate.
    internal long Estimated => ActiveSpans.Where(s => s.Value.Estimated).Sum(s => s.End - s.Start) - RemoteEstimated;
}

internal sealed class DayDevice(DayRange day, FactDevice facts, bool thisHost, AgentWindows agents)
{
    internal AgentWindows Agents => agents;
    internal string Platform => facts.Platform;
    internal SortedSet<string> TimeZones { get; } = new(StringComparer.Ordinal);
    internal List<Interval<PresenceState>> Presence { get; } = [];
    internal List<Interval<ActivityWindow>> Windows { get; } = [];
    internal List<Interval<BrowserFocus>> Tabs { get; } = [];
    internal List<Interval<AccompanyingFact>> Accompanying { get; } = [];

    internal DayRange Day { get; } = day;
    internal string Key => facts.Key;
    internal string? Name => facts.Name;
    internal bool ThisHost { get; } = thisHost;
    internal IEnumerable<(string Source, FactStream Stream)> Streams =>
        facts.Sources.SelectMany(pair => pair.Value.Select(stream => (pair.Key, stream)));
    internal long KeyPresses, MousePresses;
    internal int BookmarksAdded, BookmarksUsed, VisitCount, DownloadCount;
    internal Dictionary<string, Dictionary<string, long>> Activities { get; } = [];
    internal Dictionary<string, Dictionary<string, long>> Rows { get; } = [];
    internal List<DaySession> Sessions { get; } = [];
    internal List<Event<BrowserQuery.Visit>> Visits { get; } = [];
    internal List<Event<BrowserQuery.Download>> Downloads { get; } = [];
    internal VRChatDay VRChat { get; } = new();

    internal bool HasPhone => facts.IsPhone && Presence.Count > 0;
    internal bool HasDesktop => !facts.IsPhone && (Presence.Count > 0 || KeyPresses > 0 || MousePresses > 0);
    internal bool HasBrowser => VisitCount > 0 || DownloadCount > 0 || BookmarksAdded > 0 || BookmarksUsed > 0;

    internal DaySummary Summary => field ??= Summarize();

    private DaySummary Summarize()
    {
        var presence = ActivityQuery.PresenceFor(Presence, Day);
        return new(facts, presence, ActivityQuery.AttentionFor(Platform, presence, Windows, Tabs), Accompanying);
    }

    internal long? Touches
    {
        get
        {
            long? total = null;
            foreach (var stream in facts.Sources["android"])
                if (AndroidStream.CountTaps(stream, Day) is long taps) total = (total ?? 0) + taps;
            return total;
        }
    }

    internal void CountActivity(string source, string kind) => Count(Activities, source, kind);
    internal void CountRow(string source, string table) => Count(Rows, source, table);

    private static void Count(Dictionary<string, Dictionary<string, long>> totals, string source, string kind)
    {
        if (!totals.TryGetValue(source, out var counts)) totals.Add(source, counts = []);
        counts[kind] = counts.GetValueOrDefault(kind) + 1;
    }

    internal static IEnumerable<DayAppTotal> AppTotals(IEnumerable<AttentionSpan> attention) =>
        attention.Where(span => span.Value.App is not { Name: null, Id: null }).GroupBy(span => span.Value.App)
            .Select(group => new DayAppTotal(group.Key,
                group.Sum(span => span.End - span.Start), group.Sum(span => span.Active), group.Sum(span => span.Deducted)))
            .OrderByDescending(app => app.Active).ThenByDescending(app => app.Foreground);

    // The detailed attention list runs to hundreds of segments a day; this is the readable digest.
    internal static IEnumerable<DayTitleTotal> TitleTotals(IEnumerable<AttentionSpan> attention, long minimum) =>
        attention.Where(span => span.Value.App is not { Name: null, Id: null })
            .GroupBy(span => (span.Value.App, span.Value.Title))
            .Select(group => new DayTitleTotal(group.Key.App, group.Key.Title,
                group.Sum(span => span.End - span.Start), group.Sum(span => span.Active), group.Sum(span => span.Deducted)))
            .Where(title => title.Foreground >= minimum)
            .OrderByDescending(title => title.Active).ThenByDescending(title => title.Foreground);
}
