using System.Text.Json.Nodes;

namespace Orisumi.Cli.Day;

internal sealed record DayAttention(DayApp App, string? Title, DayTab? Tab);
internal sealed record DayAttentionSpan(long Start, long End, DayAttention Value, long Active, FactStamp? Stamp = null);
internal sealed record DayAppTotal(DayApp App, long Foreground, long Active);
internal sealed record DayTitleTotal(DayApp App, string? Title, long Foreground, long Active);

internal sealed record DaySummary(List<DaySpan<string>> Presence, List<DayAttentionSpan> Attention, long Observed, long Active);

internal sealed class DayDevice(DayRange day, FactDevice facts, bool thisHost)
{
    internal DesktopTimeline Desktop { get; } = new(facts);

    internal DayRange Day { get; } = day;
    internal string Key => facts.Key;
    internal string? Name => facts.Name;
    internal bool ThisHost { get; } = thisHost;
    internal IEnumerable<(string Source, FactStream Stream)> Databases =>
        facts.Sources.SelectMany(pair => pair.Value.Select(stream => (pair.Key, stream)));
    internal long KeyPresses, MousePresses;
    internal HashSet<string> BookmarksAdded { get; } = [];
    internal HashSet<string> BookmarksUsed { get; } = [];
    internal Dictionary<string, Dictionary<string, long>> Rows { get; } = [];
    internal List<DaySession> Sessions { get; } = [];
    internal List<DayVisit> Visits { get; } = [];
    internal List<DayDownload> Downloads { get; } = [];
    internal VRChatDay VRChat { get; } = new();

    internal bool HasDesktop => Desktop.Presence.Count > 0 || KeyPresses > 0 || MousePresses > 0;
    internal bool HasBrowser => Visits.Count > 0 || Downloads.Count > 0 || BookmarksAdded.Count > 0 || BookmarksUsed.Count > 0;

    internal DaySummary Summarize() => Desktop.Summarize(Day);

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

internal sealed class DesktopTimeline(FactDevice facts)
{
    internal bool IsChrome(DayApp app) => (facts.Platform, app.Id) is ("windows", "chrome.exe") or ("macos", "com.google.Chrome");
    internal SortedSet<string> TimeZones { get; } = new(StringComparer.Ordinal);
    internal List<DaySpan<string>> Presence { get; } = [];
    internal List<DaySpan<DayWindow>> Windows { get; } = [];
    internal List<DaySpan<DayBrowserFocus>> Tabs { get; } = [];

    internal DaySummary Summarize(DayRange day)
    {
        var presence = PresenceFor(day);
        return new(presence, AttentionFor(presence),
            presence.Where(span => span.Value != "unobserved").Sum(span => span.End - span.Start),
            presence.Where(span => span.Value == "active").Sum(span => span.End - span.Start));
    }

    internal void Emit(EventSink events, QueryRange range)
    {
        if (!events.Wants("presence") && !events.Wants("attention")) return;
        var presence = PresenceFor(range);
        if (events.Wants("presence"))
            foreach (var span in presence)
                events.Add(facts.Platform, "presence", span.Start, span.Value, span.Stamp,
                    new() { ["state"] = span.Value }, span.End);
        if (!events.Wants("attention")) return;
        foreach (var span in AttentionFor(presence))
        {
            var (app, title, tab) = span.Value;
            var data = new JsonObject
            {
                ["active_ms"] = span.Active, ["app"] = app.Name, ["app_id"] = app.Id, ["title"] = title
            };
            if (IsChrome(app))
                data["tab"] = tab == null ? null : new JsonObject { ["url"] = tab.Url, ["title"] = tab.Title };
            var summary = string.Join(" — ", new[] { app.Name, title, tab?.Title }.Where(s => !string.IsNullOrEmpty(s)));
            events.Add(facts.Platform, "attention", span.Start, summary, span.Stamp, data, span.End);
        }
    }

    private List<DaySpan<string>> PresenceFor(QueryRange day) => DayTimeline.Overlay(
        day.From < day.To ? Presence.Append(new(day.From, day.To, "unobserved")) : Presence,
        span => span.Value switch
        {
            "asleep" => 5,
            "session_inactive" => 4,
            "locked" => 3,
            "active" or "idle" => 2,
            "unknown" => 1,
            _ => 0,
        }, mergeEqualValues: true);

    private List<DayAttentionSpan> AttentionFor(List<DaySpan<string>> presence)
    {
        var windows = DayTimeline.Overlay(Windows);
        var tabs = DayTimeline.Overlay(Tabs, span => span.Value.FocusedAt);
        var contexts = new List<DaySpan<DayAttention>>();
        foreach (var (start, end, app, tab) in DayTimeline.Align(windows, tabs))
        {
            if (app is null) continue;
            var (identity, title) = app.Value;
            var browser = IsChrome(identity) ? tab : null;
            DayTimeline.Append(contexts, new(start, end, new(identity, title, browser?.Value.Tab),
                FactStamp.Latest(app.Stamp, browser?.Stamp)));
        }

        var result = new List<DayAttentionSpan>();
        foreach (var (start, end, state, context) in DayTimeline.Align(presence, contexts))
        {
            if (state is null || state.Value is "unobserved" or "asleep") continue;
            var value = context?.Value ?? new(new(null, null), null, null);
            var active = state.Value == "active" ? end - start : 0;
            if (result.Count > 0 && result[^1].End == start && result[^1].Value == value)
                result[^1] = result[^1] with { End = end, Active = result[^1].Active + active };
            else
                result.Add(new(start, end, value, active, context?.Stamp));
        }
        return result;
    }
}
