using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;

namespace Orisumi.Query.Day;

// Estimated: the source had no idle detection, so an import worked the state out from other evidence.
internal readonly record struct DayState(string Name, bool Estimated = false);
internal sealed record DayAttention(DayApp App, string? Title, DayTab? Tab);
internal sealed record DayAttentionSpan(long Start, long End, DayAttention Value, long Active, FactStamp? Stamp = null,
    FactDevice? Remote = null)
{
    internal JsonObject? RemoteData() => Remote == null ? null : new() { ["device"] = Remote.Key, ["device_name"] = Remote.Name };
}
internal sealed record DayAppTotal(DayApp App, long Foreground, long Active);
internal sealed record DayTitleTotal(DayApp App, string? Title, long Foreground, long Active);

internal sealed class DaySummary(FactDevice device, List<DaySpan<DayState>> states, List<DayAttentionSpan> attention,
    List<DaySpan<AccompanyingFact>> facts)
{
    internal FactDevice Device => device;
    internal List<DayPresence> Presence { get; } = DayPresence.Split(states, facts);
    internal List<DayAttentionSpan> Attention => attention;
    internal DaySpan<DayState>[] ActiveSpans { get; } = states.Where(s => s.Value.Name == "active").ToArray();
    internal long Observed { get; } = states.Where(s => s.Value.Name != "unobserved").Sum(s => s.End - s.Start);
    // Neither active nor idle could be told: no input was captured, or the detection was unavailable.
    internal long Unknown { get; } = states.Where(s => s.Value.Name == "unknown").Sum(s => s.End - s.Start);
    internal long Active => ActiveSpans.Sum(s => s.End - s.Start) - Remote;
    // The part of Active that rests on an estimate.
    internal long Estimated => ActiveSpans.Where(s => s.Value.Estimated).Sum(s => s.End - s.Start) - RemoteEstimated;
    internal long Remote, RemoteEstimated;
}

internal sealed class DayDevice(DayRange day, FactDevice facts, bool thisHost, AgentWindows agents)
{
    internal DesktopTimeline Desktop { get; } = new(facts, agents);

    internal DayRange Day { get; } = day;
    internal string Key => facts.Key;
    internal string? Name => facts.Name;
    internal bool ThisHost { get; } = thisHost;
    internal IEnumerable<(string Source, FactStream Stream)> Databases =>
        facts.Sources.SelectMany(pair => pair.Value.Select(stream => (pair.Key, stream)));
    internal long KeyPresses, MousePresses;
    internal HashSet<(string Item, long At)> BookmarksAdded { get; } = [];
    internal HashSet<(string Item, long At)> BookmarksUsed { get; } = [];
    internal Dictionary<string, Dictionary<string, long>> Rows { get; } = [];
    internal List<DaySession> Sessions { get; } = [];
    internal List<DayVisit> Visits { get; } = [];
    internal List<DayDownload> Downloads { get; } = [];
    internal VRChatDay VRChat { get; } = new();

    internal bool HasPhone => facts.IsPhone && Desktop.Presence.Count > 0;
    internal bool HasDesktop => !facts.IsPhone && (Desktop.Presence.Count > 0 || KeyPresses > 0 || MousePresses > 0);
    internal bool HasBrowser => Visits.Count > 0 || Downloads.Count > 0 || BookmarksAdded.Count > 0 || BookmarksUsed.Count > 0;

    internal DaySummary Summary => field ??= Desktop.Summarize(Day);

    internal static IEnumerable<DayAppTotal> AppTotals(IEnumerable<DayAttentionSpan> attention) =>
        attention.Where(span => span.Value.App is not { Name: null, Id: null }).GroupBy(span => span.Value.App)
            .Select(group => new DayAppTotal(group.Key, group.Sum(span => span.End - span.Start), group.Sum(span => span.Active)))
            .OrderByDescending(app => app.Active).ThenByDescending(app => app.Foreground);

    // The detailed attention list runs to hundreds of segments a day; this is the readable digest.
    internal static IEnumerable<DayTitleTotal> TitleTotals(IEnumerable<DayAttentionSpan> attention, long minimum) =>
        attention.Where(span => span.Value.App is not { Name: null, Id: null })
            .GroupBy(span => (span.Value.App, span.Value.Title))
            .Select(group => new DayTitleTotal(group.Key.App, group.Key.Title,
                group.Sum(span => span.End - span.Start), group.Sum(span => span.Active)))
            .Where(title => title.Foreground >= minimum)
            .OrderByDescending(title => title.Active).ThenByDescending(title => title.Foreground);
}

internal sealed class DesktopTimeline(FactDevice facts, AgentWindows agents)
{
    internal JsonObject? AgentData(DayAttention attention) => agents.Find(attention.App, attention.Title) is not { } session ? null
        : new() { ["source"] = session.Source, ["id"] = session.Id };

    // Browsers the extension runs in. Only the focused one has a focused window, so its tab needs no further match.
    internal bool IsBrowser(DayApp app) => (facts.Platform, app.Id) is
        ("windows", "chrome.exe" or "msedge.exe") or ("macos", "com.google.Chrome" or "com.microsoft.edgemac");
    internal SortedSet<string> TimeZones { get; } = new(StringComparer.Ordinal);
    internal List<DaySpan<DayState>> Presence { get; } = [];
    internal List<DaySpan<DayWindow>> Windows { get; } = [];
    internal List<DaySpan<DayBrowserFocus>> Tabs { get; } = [];
    internal List<DaySpan<AccompanyingFact>> Accompanying { get; } = [];

    internal DaySummary Summarize(QueryRange range, bool attention = true)
    {
        var presence = PresenceFor(range);
        return new(facts, presence, attention ? AttentionFor(presence) : [], Accompanying);
    }

    internal void Emit(EventSink events, DaySummary desktop)
    {
        if (events.Wants("presence"))
            foreach (var span in desktop.Presence)
                events.Add(facts.Platform, "presence", span.Start, span.State, span.Stamp, span.Data(), span.End);
        if (!events.Wants("attention")) return;
        foreach (var span in desktop.Attention)
        {
            var (app, title, tab) = span.Value;
            var data = new JsonObject
            {
                ["active_ms"] = span.Active, ["app"] = app.Name, ["app_id"] = app.Id, ["title"] = title
            };
            if (span.RemoteData() is { } remote) data["remote"] = remote;
            if (IsBrowser(app))
                data["tab"] = tab == null ? null : new JsonObject { ["url"] = tab.Url, ["title"] = tab.Title };
            if (AgentData(span.Value) is { } agent) data["agent"] = agent;
            var summary = string.Join(" — ", new[] { app.Name, title, tab?.Title }.Where(s => !string.IsNullOrEmpty(s)));
            events.Add(facts.Platform, "attention", span.Start, summary, span.Stamp, data, span.End);
        }
    }

    private List<DaySpan<DayState>> PresenceFor(QueryRange day) => DayTimeline.Overlay(
        day.From < day.To ? Presence.Append(new(day.From, day.To, new("unobserved"))) : Presence,
        span => span.Value.Name switch
        {
            "asleep" => 5,
            "session_inactive" => 4,
            "locked" => 3,
            "active" or "idle" => 2,
            "unknown" or "screen_off" => 1,
            _ => 0,
        }, mergeEqualValues: true);

    private List<DayAttentionSpan> AttentionFor(List<DaySpan<DayState>> presence)
    {
        var windows = DayTimeline.Overlay(Windows);
        var tabs = DayTimeline.Overlay(Tabs, span => span.Value.FocusedAt);
        var contexts = new List<DaySpan<DayAttention>>();
        foreach (var (start, end, app, tab) in DayTimeline.Align(windows, tabs))
        {
            if (app is null) continue;
            var (identity, title) = app.Value;
            var browser = IsBrowser(identity) ? tab : null;
            DayTimeline.Append(contexts, new(start, end, new(identity, title, browser?.Value.Tab),
                FactStamp.Latest(app.Stamp, browser?.Stamp)));
        }

        var result = new List<DayAttentionSpan>();
        foreach (var (start, end, state, context) in DayTimeline.Align(presence, contexts))
        {
            if (state is null || state.Value.Name is "unobserved" or "asleep" or "screen_off") continue;
            var value = context?.Value ?? new(new(null, null), null, null);
            var active = state.Value.Name == "active" ? end - start : 0;
            if (result.Count > 0 && result[^1].End == start && result[^1].Value == value)
                result[^1] = result[^1] with { End = end, Active = result[^1].Active + active };
            else
                result.Add(new(start, end, value, active, context?.Stamp));
        }
        return result;
    }
}
