using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;
using Orisumi.Desktop;

namespace Orisumi.Cli.Capture;

/// Today on this host as the desktop shells show it: every rule about what counts as a break, a normal gap or a
/// problem is here, so the shells only place and word it. Times are UTC milliseconds, spans are [start, end].
internal static partial class CaptureToday
{
    private const string NoSources = "no_sources";
    private const string AllOn = "all_on";
    private const string AllOff = "all_off";
    private const string SomeOff = "some_off";
    private const string Wrong = "wrong";
    internal static readonly string[] HeadlineCodes = [NoSources, AllOn, AllOff, SomeOff, Wrong];

    private const string Capturing = "capturing";
    private const string Waiting = "waiting";
    private const string Idle = "idle";
    private const string ChannelDown = "channel_down";
    internal static readonly string[] StateCodes = [Capturing, Waiting, Idle, ChannelDown];

    /// A run confirmed this recently is drawn up to now.
    private const long StaleMs = 5 * 60_000;
    /// Runs and states that touch within a minute are one span, so restarts don't break the bar.
    private const long JoinMs = 60_000;
    /// Something unreadable for less than this is a hiccup: its failed read is listed, and the channel isn't called down.
    private const long BriefMs = 60_000;
    /// Reads are drawn as ticks; more than one in three minutes falls on the same place.
    private const long ReadMs = 3 * 60_000;
    private const int IssueLimit = 6;
    private const int LatestLimit = 3;

    // Nothing to read while the session is locked or the machine sleeps, and no title without a focused window.
    // macOS says session_paused; Windows says which of these it is.
    private static readonly HashSet<string> ExpectedGaps = ["session_paused", "session_inactive", "system_sleep", "no_focused_window"];
    internal static readonly string[] Issues =
        ["read_failed", "delivery_rejected", "snapshot_timeout", "reconciliation_changed", "source_records_removed"];
    /// The browser's own housekeeping: worth a line under the browser, not among the day's latest.
    private static readonly HashSet<string> Quiet = ["reconciliation_changed", "source_records_removed", "unavailable"];

    /// What the person did first, then the devices and the session around it.
    internal static readonly string[] ChannelOrder =
    [
        "applications", "windows", "taskbar_windows", "window_title", "window_focus", "input", "afk",
        "audio_output", "microphone", "camera", "screen_lock", "user_session", "display_sleep", "system_sleep",
        "clock", "time_zone", "tabs", "history", "bookmarks", "downloads",
    ];

    internal static async Task Write(Instance instance, ICollectorJobs jobs, TextWriter output, CancellationToken token)
    {
        var status = await CaptureStatus.Read(instance, jobs, token);
        output.WriteLine(JsonSerializer.Serialize(Read(instance.Store, status, TimeZoneInfo.Local), TodayJson.Default.Today));
    }

    internal static Today Read(Store store, CaptureStatus.Status status, TimeZoneInfo zone)
    {
        var now = status.GeneratedAtUtcMs;
        var day = DayOf(now, zone);
        var host = HostIdentity.Read();
        var written = store.FactSources().ToLookup(SourceCollectors.Of);
        var sources = status.Collectors.Select(collector =>
        {
            var streams = written[collector.Name].SelectMany(source => FactStream.Read(store, source).Where(stream => stream.Host.IsThisHost(host)).Select(stream =>
            {
                var (runs, rows) = CaptureCoverage.Read(source, stream, day.Start, now + 1);
                return (Main: source == collector.Name, stream.Id, Runs: runs, Rows: rows);
            })).ToLookup(stream => stream.Main);
            return ReadSource(collector, day, now, [.. streams[true].Select(stream => (stream.Id, stream.Runs, stream.Rows))],
                [.. streams[false].SelectMany(stream => stream.Rows)]);
        }).ToList();

        // The computer's own source stands for the day: the others wait for their programs.
        var main = sources.FirstOrDefault(source => source.Name == Platforms.Current)?.Runs ?? [];
        var breaks = main.Skip(1).Select((run, index) => run[0] - main[index][1]).ToList();
        // Not capturing now is a break that hasn't ended.
        if (main.Count > 0 && main[^1][1] < now) breaks.Add(now - main[^1][1]);
        var latest = sources.SelectMany(source => source.Issues.Where(issue => !Quiet.Contains(issue.Code)).GroupBy(issue => issue.Code)
            .Select(same => same.First() with { Source = source.Name, Count = same.Sum(issue => issue.Count) }).Take(1))
            .OrderByDescending(issue => issue.AtUtcMs).Take(LatestLimit).ToList();
        var healths = sources.Select(source => source.Health).ToArray();
        var (headline, count) = Headline(healths);
        // Also a job whose supervisor is gone: it would come back, so it must stay possible to stop it.
        var loaded = status.Collectors.Any(collector => collector.Job.Supervised || collector.Job.Registered);
        return new(status.Instance, status.Store, status.HostIdentity, status.DisplayVersion, now, CaptureStatus.Overall(healths), headline, count, loaded, day,
            main.Sum(run => run[1] - run[0]), breaks.Count, breaks.Sum(), sources.Sum(source => source.ReadFailures), latest, sources);
    }

    /// What the shells say first, as a code they translate, and how many sources it is about.
    internal static (string Code, int Count) Headline(IReadOnlyCollection<string> healths)
    {
        var wrong = healths.Count(health => health != "ok");
        var stopped = healths.Count(health => health == "stopped");
        return healths.Count == 0 ? (NoSources, 0) : wrong == 0 ? (AllOn, healths.Count) : stopped == healths.Count ? (AllOff, stopped)
            : stopped == wrong ? (SomeOff, stopped) : (Wrong, wrong);
    }

    /// Local midnight before and after the moment, with every third hour between; a day with a clock change isn't 24 hours.
    internal static Day DayOf(long now, TimeZoneInfo zone)
    {
        var date = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(now), zone).Date;
        return new(First(date), First(date.AddDays(1)), [.. Enumerable.Range(0, 9).Select(third => First(date.AddHours(third * 3)))]);

        long First(DateTime local)
        {
            // An hour the clock skips begins where the skip ends; on a repeated one the larger offset is the earlier instant.
            while (zone.IsInvalidTime(local)) local = local.AddMinutes(15);
            var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
            return new DateTimeOffset(local, offset).ToUnixTimeMilliseconds();
        }
    }

    /// `attached` is what the collector's other sources say, such as x and bilibili for the browser: only their failures count here.
    internal static Source ReadSource(CaptureStatus.CollectorStatus collector, Day day, long now,
        IReadOnlyList<(string Stream, IReadOnlyDictionary<long, FactStream.Run> Runs, List<CaptureCoverage.Evidence> Rows)> streams,
        IReadOnlyList<CaptureCoverage.Evidence>? attached = null)
    {
        // Without a stop a run lasts only while the process that began it does; one before that was killed.
        var alive = collector.Agent.State == "running" ? collector.Job.StartedAtUtcMs ?? long.MinValue : long.MaxValue;
        // recent_runs[0] is the latest run with its stream; it may not have confirmed yet.
        var running = !collector.Problems.Contains("restarting") &&
            collector.RecentRuns.FirstOrDefault() is { StoppedAtUtcMs: null } open && open.StartedAtUtcMs >= alive ? open : null;
        var ends = new Dictionary<(string Stream, long Run), long>();
        var runs = new List<long[]>();
        var issues = new List<Issue>();
        foreach (var (stream, all, rows) in streams)
        {
            // Channel rows and failed reads carry their run's id too, so only the mode tells the run itself.
            foreach (var row in rows.Where(row => row.Mode == "run"))
            {
                long end;
                if (row.Stop is { } stopped) end = Math.Min(stopped, now);
                else if (all[row.Run].Confirmed is { } confirmed) end = row.Start >= alive && now - confirmed < StaleMs ? now : confirmed;
                else if (running?.Stream == stream && running.RunId == row.Run && running.StartedAtUtcMs == row.Start) end = now;
                else continue;
                var start = Math.Max(day.Start, row.Start);
                if (start >= end) continue;
                ends[(stream, row.Run)] = end;
                runs.Add([start, end]);
                if (row.Kind == "failed") issues.Add(new(end, null, "run_failed", FirstLine(row.Detail)));
            }
        }
        // While the desktop side is away the browser extension keeps reading and hands it over with the next run: no break there.
        foreach (var (_, all, rows) in streams)
        {
            foreach (var late in rows.Where(row => row.Kind == "complete" && row.Start < all[row.Run].Start).GroupBy(row => row.Run))
            {
                var at = late.Select(row => row.Start).Append(all[late.Key].Start).Order().ToArray();
                runs.AddRange(at.Zip(at.Skip(1), (from, to) => new[] { Math.Max(day.Start, from), to }).Where(span => span[1] > span[0] && span[1] - span[0] < StaleMs));
            }
        }
        runs = Joined(runs);

        var channels = streams.SelectMany(entry => entry.Rows.Where(row => row.Mode != "run").Select(row => (entry.Stream, Row: row,
                Profile: collector.Name == "browser" ? CaptureCoverage.Profile(entry.Runs[row.Run]) : default)))
            .GroupBy(item => (item.Row.Scope, item.Profile)).Select(group =>
            {
                var on = new List<long[]>();
                var off = new List<Gap>();
                var reads = new List<long>();
                var down = default(CaptureCoverage.Evidence);
                // A timeout that ended is written twice: the channel's state while it lasted, and the whole of it afterwards.
                var timeouts = group.Where(item => item.Row is { Kind: "unavailable", Detail: "snapshot_timeout" }).Select(item => (item.Stream, item.Row.Run, item.Row.Start)).ToHashSet();
                foreach (var (stream, row, _) in group)
                {
                    if (row.Kind == "snapshot_timeout" && timeouts.Contains((stream, row.Run, row.Start))) continue;
                    long? runEnd = ends.TryGetValue((stream, row.Run), out var known) ? known : null;
                    var start = Math.Max(day.Start, row.Start);
                    var end = Math.Min(now, row.Stop ?? runEnd ?? row.Start);
                    var state = row.Kind is "available" or "unavailable" or "snapshot_timeout";
                    // Superseded states are closed by the order they were written in, also within one millisecond, so
                    // the last open one is the present. It only says something about now while its run lasts.
                    if (state && runEnd == now && row.Stop is null && row.Start < now && (down is null || down.Start < row.Start)) down = row;
                    if (row.Kind == "available" && end > start) on.Add([start, end]);
                    var expected = row.Kind == "unavailable" && row.Detail is { } detail && ExpectedGaps.Contains(detail);
                    if (row.Kind is "unavailable" or "snapshot_timeout" && !expected && end > start) off.Add(new(start, end, row.Detail ?? row.Kind));
                    if (row.Start < day.Start) continue;
                    if (row.Kind is "complete" or "range_read") reads.Add(row.Start);
                    if (Issues.Contains(row.Kind) || row.Kind == "unavailable" && !expected && end - start >= BriefMs)
                        issues.Add(new(row.Start, row.Scope, row.Kind, FirstLine(row.Detail)));
                }
                var broken = down is { Kind: not "available" } && now - down.Start >= BriefMs && !(down.Detail is { } reason && ExpectedGaps.Contains(reason)) ? down.Detail ?? down.Kind : null;
                return (group.Key.Profile, Channel: new Channel(group.Key.Scope, null, Joined(on), off,
                    [.. reads.Select(at => day.Start + (at - day.Start) / ReadMs * ReadMs).Distinct().Order()], reads.Count, broken));
            }).Where(item => item.Channel is { On.Count: > 0 } or { Off.Count: > 0 } or { ReadCount: > 0 }).ToList();
        var profiles = channels.Select(item => item.Profile).Distinct().ToArray();
        var named = channels.Select(item => profiles.Length < 2 ? item.Channel : item.Channel with { Profile = ProfileName(item.Profile, profiles) })
            .OrderBy(channel => Array.IndexOf(ChannelOrder, channel.Scope) is var order and >= 0 ? order : ChannelOrder.Length)
            .ThenBy(channel => channel.Scope, StringComparer.Ordinal).ThenBy(channel => channel.Profile, StringComparer.Ordinal).ToList();

        foreach (var row in attached ?? [])
            if (row.Start >= day.Start && Issues.Contains(row.Kind)) issues.Add(new(row.Start, row.Scope, row.Kind, FirstLine(row.Detail)));

        var live = runs.Count > 0 && runs[^1][1] == now;
        // One code for what the source is doing: its first problem, or a channel that is down while its process runs, or
        // that it captures. The browser has no open run while it is closed; that is not a problem.
        var state = collector.Problems.Count > 0 ? collector.Problems[0]
            : live ? Capturing : collector.Name == "browser" ? Waiting : Idle;
        var lost = collector.Health == "ok" ? named.FirstOrDefault(channel => channel.Down is not null) : null;
        return new(collector.Name, lost is null ? collector.Health : "attention", lost is null ? state : ChannelDown, lost?.Scope,
            live ? runs[^1][0] : null, live ? null : runs.Count > 0 ? runs[^1][1] : day.Start,
            streams.SelectMany(entry => entry.Rows).Concat(attached ?? []).Count(row => row.Kind == "read_failed" && row.Start >= day.Start), runs, named, Repeated(issues));
    }

    private static string? ProfileName((string? Browser, string? Profile) profile, (string? Browser, string? Profile)[] all)
    {
        var browser = profile.Browser is { Length: > 0 } name ? char.ToUpperInvariant(name[0]) + name[1..] : null;
        if (all.Count(other => other.Browser == profile.Browser) == 1) return browser;
        return string.Join(' ', new[] { browser, profile.Profile is { Length: > 12 } id ? id[..8] : profile.Profile }.OfType<string>());
    }

    private static List<long[]> Joined(IEnumerable<long[]> spans)
    {
        var result = new List<long[]>();
        foreach (var span in spans.OrderBy(span => span[0]))
        {
            if (result.Count > 0 && span[0] - result[^1][1] < JoinMs) result[^1] = [result[^1][0], Math.Max(result[^1][1], span[1])];
            else result.Add(span);
        }
        return result;
    }

    /// Newest first; the same kind of failure again is counted, not listed again. Its details differ by process id.
    private static List<Issue> Repeated(IEnumerable<Issue> issues) =>
        [.. issues.GroupBy(issue => (issue.Scope, issue.Code)).Select(same => same.MaxBy(issue => issue.AtUtcMs)! with { Count = same.Count() })
            .OrderByDescending(issue => issue.AtUtcMs).Take(IssueLimit)];

    private static string? FirstLine(string? text) => text?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

    internal sealed record Today(string Instance, string Store, string HostIdentity, string DisplayVersion, long GeneratedAtUtcMs, string Health, string Headline, int HeadlineCount,
        bool Loaded, Day Day, long RecordedMs, int Breaks, long BrokenMs, int ReadFailures, List<Issue> Issues, List<Source> Collectors);
    internal sealed record Day(long Start, long End, long[] Hours);
    /// `since` while it captures, otherwise `stopped`; `channel` names the one that is down.
    internal sealed record Source(string Name, string Health, string State, string? Channel, long? SinceUtcMs, long? StoppedUtcMs, int ReadFailures,
        List<long[]> Runs, List<Channel> Channels, List<Issue> Issues);
    /// `profile` is set when the source read more than one browser profile, `down` while the channel can't be read.
    internal sealed record Channel(string Scope, string? Profile, List<long[]> On, List<Gap> Off, List<long> Reads, int ReadCount, string? Down);
    internal sealed record Gap(long Start, long End, string Reason);
    internal sealed record Issue(long AtUtcMs, string? Scope, string Code, string? Detail, int Count = 1,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
    [JsonSerializable(typeof(Today))]
    private sealed partial class TodayJson : JsonSerializerContext;
}
