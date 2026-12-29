using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

public readonly record struct ForegroundWindow(AppInfo App, string? Title, string? TabUrl, string? TabTitle, string? RemoteDevice);
public sealed record DeviceActivity(string Device, string? DeviceName, string Platform,
    IReadOnlyList<Interval<PresenceState>> Presence, IReadOnlyList<Interval<ForegroundWindow>> Windows,
    IReadOnlyList<(long Start, long End)> DeductedSpans);

internal sealed record ActivityWindow(AppInfo App, string? Title);
internal sealed record Attention(AppInfo App, string? Title, BrowserTab? Tab);
internal sealed record AttentionSpan(long Start, long End, Attention Value, long Active, FactStamp? Stamp = null,
    FactDevice? Remote = null, long Deducted = 0);

internal class ActivitySummary(FactDevice device, List<Interval<PresenceState>> states, List<AttentionSpan> attention)
{
    internal FactDevice Device => device;
    internal List<Interval<PresenceState>> States => states;
    internal List<AttentionSpan> Attention => attention;
    internal Interval<PresenceState>[] ActiveSpans => field ??= states.Where(s => s.Value.Name == "active").ToArray();
    internal List<Interval<PresenceState>> DeductedSpans { get; } = [];
    internal long Remote => DeductedSpans.Sum(s => s.End - s.Start);
    internal long RemoteEstimated => DeductedSpans.Where(s => s.Value.Estimated).Sum(s => s.End - s.Start);
}

public static class ActivityQuery
{
    internal static bool HasDesktop(FactDevice facts) =>
        facts.Platform is "windows" or "macos" && facts.Sources.ContainsKey(facts.Platform);

    internal static bool HasPresence(FactDevice facts) =>
        HasDesktop(facts) || facts.IsPhone && facts.Sources.ContainsKey(facts.Platform);

    // Presence remains continuous across midnight. The peer label can cover more time than the deduction.
    public static IEnumerable<DeviceActivity> Read(Store store, QueryRange range, bool resolveRemote = false, bool includeTabs = true)
    {
        if (range.From >= range.To) yield break;
        TitleRules? titles = null;
        var summaries = new List<ActivitySummary>();
        // Host names can come from any source, including ones that do not report activity.
        foreach (var device in FactDevice.Read(store).Where(HasPresence))
            summaries.Add(ReadDevice(device, range, titles ??= TitleRules.Read(store), includeTabs));
        if (resolveRemote) RemoteDesktop.Resolve(summaries.Where(s => !s.Device.IsPhone));
        foreach (var summary in summaries)
        {
            var device = summary.Device;
            yield return new(device.Key, device.Name, device.Platform, summary.States,
                summary.Attention.Select(s => new Interval<ForegroundWindow>(s.Start, s.End,
                    new(s.Value.App, s.Value.Title, s.Value.Tab?.Url, s.Value.Tab?.Title, s.Remote?.Key), s.Stamp)).ToArray(),
                summary.DeductedSpans.Select(s => (s.Start, s.End)).ToArray());
        }
    }

    internal static ActivitySummary ReadDevice(FactDevice device, QueryRange range, TitleRules? titles, bool includeTabs,
        Action<Interval<AudioOutput>>? playing = null)
    {
        var states = new List<Interval<PresenceState>>();
        var windows = new List<Interval<ActivityWindow>>();
        IEnumerable<Interval<BrowserFocus>> tabs = [];
        foreach (var (source, streams) in device.Sources)
            switch (source)
            {
                case "windows" or "macos":
                    foreach (var stream in streams)
                    {
                        if (DesktopStream.Open(source, stream, range) is not { } reader) continue;
                        states.AddRange(reader.States());
                        if (playing != null)
                            foreach (var span in reader.Audio(playingOnly: true)) playing(span);
                        if (titles != null)
                            foreach (var window in reader.Windows(titles)) Intervals.Append(windows, window);
                    }
                    break;
                case "android":
                    var android = new AndroidStream(range, states.Add, window => Intervals.Append(windows, window));
                    foreach (var stream in streams) android.Read(stream);
                    break;
                case "browser" when includeTabs && titles != null:
                    tabs = BrowserQuery.Focus(streams, range, titles);
                    break;
            }
        var presence = PresenceFor(states, range);
        return new(device, presence, titles == null ? [] : AttentionFor(device.Platform, presence, windows, tabs));
    }

    internal static IEnumerable<Interval<string>> TimeZones(IReadOnlyList<string> paths, StreamContext context, QueryRange range)
    {
        foreach (var span in SegmentFolder.FoldField(paths, context, "system", "time_zone", range.From, range.To, (row, i) => row.Text(i), null, ""))
            if (span.Value is { Length: > 0 } zone) yield return new(span.Start, span.End, zone);
    }

    internal static bool IsBrowser(string platform, AppInfo app) => BrowserProduct(platform, app) != null;

    private static string? BrowserProduct(string platform, AppInfo app) => (platform, app.Id?.ToLowerInvariant()) switch
    {
        ("windows", "chrome.exe") or ("macos", "com.google.chrome") => "chrome",
        ("windows", "msedge.exe") or ("macos", "com.microsoft.edgemac") => "edge",
        _ => null
    };

    internal static List<Interval<PresenceState>> PresenceFor(IEnumerable<Interval<PresenceState>> states, QueryRange range) => Intervals.Overlay(
        range.From < range.To ? states.Append(new(range.From, range.To, new("unobserved"))) : states,
        span => span.Value.Name switch
        {
            "asleep" => 5,
            "session_inactive" => 4,
            "locked" => 3,
            "active" or "idle" => 2,
            "unknown" or "screen_off" => 1,
            _ => 0,
        }, mergeEqualValues: true);

    internal static List<AttentionSpan> AttentionFor(string platform, List<Interval<PresenceState>> presence,
        IEnumerable<Interval<ActivityWindow>> windows, IEnumerable<Interval<BrowserFocus>> tabs)
    {
        var apps = Intervals.Overlay(windows);
        var profiles = tabs.ToLookup(t => t.Value.Browser);
        var contexts = new List<Interval<Attention>>();
        foreach (var group in apps.GroupBy(a => BrowserProduct(platform, a.Value.App)))
        {
            var focus = group.Key == null ? [] : Intervals.Overlay(profiles[group.Key], span => span.Value.FocusedAt);
            foreach (var (start, end, app, tab) in Intervals.Align(group.ToArray(), focus))
            {
                if (app is null) continue;
                var (identity, title) = app.Value;
                Intervals.Append(contexts, new(start, end, new(identity, title, tab?.Value.Tab),
                    FactStamp.Latest(app.Stamp, tab?.Stamp)));
            }
        }
        contexts.Sort((a, b) => a.Start.CompareTo(b.Start));

        var result = new List<AttentionSpan>();
        foreach (var (start, end, state, context) in Intervals.Align(presence, contexts))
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
