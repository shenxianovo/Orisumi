using System.Text.Json.Nodes;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli.Capture;
using Orisumi.Core;
using Orisumi.Desktop;
using Row = Orisumi.Cli.Capture.CaptureCoverage.Evidence;
using Run = Orisumi.Capture.Segments.FactStream.Run;

internal static class CaptureTodayChecks
{
    internal static void Run()
    {
        // The rules both desktop windows draw by. Times below are minutes into a day that starts at zero.
        const long Minute = 60_000;
        const long Now = 1000 * Minute;
        var day = new CaptureToday.Day(0, 1440 * Minute, []);

        // Runs: a run confirmed lately reaches now, one that stopped confirming ends there, a restart doesn't break the bar.
        var runs = Source("macos", [Stream("a", [Ran(1, -30, 200), Ran(2, 200.5, 300), Ran(3, 400, null, confirmed: 998)])]);
        Check(Spans(runs.Runs) == "0-300 400-1000", "runs join within a minute and start at midnight: " + Spans(runs.Runs));
        Check(runs is { SinceUtcMs: 400 * Minute, StoppedUtcMs: null }, "a live source says since when");
        var stale = Source("macos", [Stream("a", [Ran(1, 100, null, confirmed: 900)])], state: "stale", health: "attention");
        Check(Spans(stale.Runs) == "100-900" && stale is { StoppedUtcMs: 900 * Minute, SinceUtcMs: null, State: "stale" }, "an unconfirmed run ends at its last confirmation");
        var absent = Source("claude", [], state: "not_running", health: "attention");
        Check(absent is { StoppedUtcMs: 0, Runs.Count: 0 }, "a source without a run today has been off since midnight");

        // Killed before its first confirmation: only the process that is still running proves the run.
        var killed = Stream("a", [Ran(1, 10, null)]);
        Check(Source("browser", [killed]).Runs.Count == 0, "killed before the first confirmation");
        Check(Spans(Source("browser", [killed], live: ("running", "a", [])).Runs) == "10-1000", "the running process proves its run");
        Check(Source("browser", [killed], live: ("waiting", "a", [])).Runs.Count == 0 &&
            Source("browser", [killed], live: ("running", "b", [])).Runs.Count == 0 &&
            Source("browser", [killed], live: ("running", "a", ["restarting"])).Runs.Count == 0, "only the active stream and process count");

        // Killed right after confirming, then started again: the old run ended there, whatever the new process does.
        var replaced = Source("macos", [Stream("a", [Ran(1, 100, null, confirmed: 998), Ran(2, 999, 999.5)], At("input", "unavailable", 200, detail: "permission_denied"))], state: "idle", began: 998.5);
        Check(Spans(replaced.Runs) == "100-998 999-999" && replaced is { SinceUtcMs: null, State: "idle" } && replaced.Channels.Single().Down is null, "a killed run doesn't reach the present: " + Spans(replaced.Runs));
        Check(Source("browser", [killed], live: ("running", "a", []), began: 500) is { Runs.Count: 0, State: "waiting" }, "a run before this process proves nothing");
        Check(Spans(Source("macos", [Stream("a", [Ran(1, 100, null, confirmed: 998)])], live: ("exited", "", ["not_running"]), health: "attention").Runs) == "100-998", "without a process the run ended");
        // The profile opened last was closed again, the other one still captures.
        Check(Source("browser", [Stream("a", [Ran(1, 100, null, confirmed: 999)]), Stream("b", [Ran(1, 500, 600)])]) is { State: "capturing" }, "one connected profile captures");
        // The extension kept reading while the desktop side was away, but not in the hour the browser was closed.
        var late = Source("browser", [Stream("a", [Ran(1, 100, 200), Ran(2, 300, null, confirmed: 999)],
            [.. new[] { 200.5, 204, 208, 280, 284, 288, 292, 296 }.Select(at => At("tabs", "complete", at, at) with { Run = 2 }), At("history", "range_read", 210, 300) with { Run = 2 }])]);
        Check(Spans(late.Runs) == "100-208 280-1000", "reads handed over later are no break: " + Spans(late.Runs));

        // Channels: a state left open lasts as long as its own stream's run.
        var twoStreams = Source("browser", [Stream("a", [Ran(1, 1, null, confirmed: 500)], At("tabs", "snapshot_timeout", 20)), Stream("b", [Ran(1, 1, 800)])]);
        Check(twoStreams.Channels.Single().Off.Single() is { Start: 20 * Minute, End: 500 * Minute } && twoStreams.State == "waiting", "a run's end belongs to its stream");
        foreach (var order in new[] { false, true })
        {
            Row[] states = [At("input", "available", 20, 20), At("input", "unavailable", 20, detail: "permission_denied")];
            var lost = Source("macos", [Stream("a", [Ran(1, 1, null, confirmed: 999)], order ? [.. states.Reverse()] : states)],
                health: "attention", live: ("running", "a", ["channel_down"]));
            Check(lost is { State: "channel_down", Channel: "input", Health: "attention" } && lost.Channels.Single().Down == "permission_denied",
                "a channel lost within the millisecond it came is down");
        }
        Check(Source("macos", [Stream("a", [Ran(1, 1, null, confirmed: 999)], At("window_title", "unavailable", 999.5, detail: "focus_unavailable"))])
            is { State: "capturing", Issues.Count: 0 }, "a channel lost for seconds is not down");
        Check(Source("browser", [], live: ("running", "", ["restarting", "stale"]), health: "attention").State == "restarting", "a source's state is its first problem");
        var timeout = Source("browser", [Stream("a", [Ran(1, 1, null, confirmed: 999)], At("tabs", "snapshot_timeout", 20), At("tabs", "delivery_rejected", 30, 30))],
            health: "attention", live: ("running", "a", ["channel_down"]));
        Check(timeout is { State: "channel_down", Channel: "tabs" } && timeout.Issues.Select(issue => issue.Code).SequenceEqual(["delivery_rejected", "snapshot_timeout"]),
            "a later event doesn't close an open timeout");
        var over = Source("browser", [Stream("a", [Ran(1, 1, null, confirmed: 999)], At("tabs", "available", 1, 20), At("tabs", "unavailable", 20, 25, "snapshot_timeout"),
            At("tabs", "snapshot_timeout", 20, 25), At("tabs", "available", 25))]);
        Check(over.Channels.Single().Off.Count == 1 && over.Issues.Single() is { Count: 1, Detail: "snapshot_timeout" }, "a timeout that ended is one gap and one issue");
        var ended = Source("macos", [Stream("a", [Ran(1, 1, 500)], At("input", "unavailable", 20, 500, "permission_denied"))], state: "not_loaded", health: "stopped");
        Check(ended is { State: "not_loaded", Health: "stopped", Channel: null } && ended.Channels.Single().Down is null, "a stopped source has no channel down");

        // Gaps: a locked session is no problem; seconds without a window come with their failed read.
        var quiet = Source("windows", [Stream("a", [Ran(1, 0, null, confirmed: 999)],
            At("window_title", "available", 0, 100), At("window_title", "unavailable", 100, 200, "no_focused_window"), At("window_title", "available", 200, 300),
            At("window_title", "unavailable", 300, 300.5, "read_failed"), At("window_title", "read_failed", 300, 300, "ax=1 pid=2"),
            At("window_title", "read_failed", 310, 310, "ax=1 pid=3"), At("window_title", "available", 300.5, 700), At("window_title", "unavailable", 700, detail: "system_sleep"))]);
        var title = quiet.Channels.Single();
        Check(Spans(title.On) == "0-100 200-700" && title.Off.Single() is { Start: 300 * Minute, Reason: "read_failed" } && title.Down is null, "normal gaps are left empty: " + Spans(title.On));
        Check(quiet is { State: "capturing", ReadFailures: 2 } && quiet.Issues.Single() is { Code: "read_failed", Count: 2, AtUtcMs: 310 * Minute, Detail: "ax=1 pid=3" }, "a repeated failure is counted");
        Check(Source("macos", [Stream("a", [Ran(1, 0, null, confirmed: 999)], At("input", "available", 0, 10), At("input", "unavailable", 10, 12, "lost"), At("input", "available", 12))])
            .Issues.Single() is { Code: "unavailable", Scope: "input" }, "a channel lost for minutes is listed");
        var failed = Source("codex", [Stream("a", [Ran(1, 0, 90, reason: "failed", error: "first line\nsecond")])], state: "run_failed", health: "attention");
        Check(failed.Issues.Single() is { Code: "run_failed", Detail: "first line", AtUtcMs: 90 * Minute }, "a failed run is listed where it ended");

        // Reads: ticks at most every three minutes, the count in full, nothing from yesterday.
        var read = Source("browser", [Stream("a", [Ran(1, -60, null, confirmed: 999)],
            At("history", "range_read", -5, -5), At("history", "range_read", 1, 1), At("history", "complete", 2, 2), At("history", "range_read", 7, 7))]);
        Check(read.Channels.Single() is { ReadCount: 3, Profile: null } history && history.Reads.SequenceEqual([0, 6 * Minute]), "reads");

        // Two profiles of one browser keep their own lanes; the order is what the person did first.
        var profiles = Source("browser", [
            Stream("a", [Ran(1, 0, null, confirmed: 999, config: """{"browser":"chrome","profileId":"0123456789abcdef"}""")], At("history", "complete", 5, 5), At("tabs", "complete", 5, 5)),
            Stream("b", [Ran(1, 0, null, confirmed: 999, config: """{"browser":"chrome","profileId":"Default"}""")], At("tabs", "complete", 5, 5)),
            Stream("c", [Ran(1, 0, null, confirmed: 999, config: """{"browser":"edge","profileId":"Default"}""")], At("tabs", "complete", 5, 5))]);
        Check(string.Join(", ", profiles.Channels.Select(channel => $"{channel.Scope} {channel.Profile}")) == "tabs Chrome 01234567, tabs Chrome Default, tabs Edge, history Chrome 01234567",
            "profiles: " + string.Join(", ", profiles.Channels.Select(channel => $"{channel.Scope} {channel.Profile}")));

        // A day with a clock change has 23 or 25 hours, and its hours stay where the clock says.
        foreach (var (at, hours, six) in new[] { ("2026-03-08T12:00:00Z", 23, 5), ("2026-11-01T12:00:00Z", 25, 7), ("2026-06-01T12:00:00Z", 24, 6) })
        {
            var changed = CaptureToday.DayOf(DateTimeOffset.Parse(at).ToUnixTimeMilliseconds(), TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
            Check(changed.End - changed.Start == hours * 60 * Minute && changed.Hours.Length == 9 && changed.Hours[0] == changed.Start && changed.Hours[^1] == changed.End &&
                changed.Hours[2] - changed.Start == six * 60 * Minute, $"{at} has {hours} hours");
        }
        var midnight = DateTimeOffset.Parse("2020-11-01T04:00:00Z").ToUnixTimeMilliseconds();
        var repeated = CaptureToday.DayOf(midnight + 30 * Minute, TimeZoneInfo.FindSystemTimeZoneById("America/Havana"));
        Check(repeated.Start == midnight && repeated.End - midnight == 25 * 60 * Minute, "a repeated midnight starts the day once");

        // The headline counts what needs a look, and says stopped only when nothing else is wrong.
        foreach (var (healths, code, count) in new (string[], string, int)[]
        {
            ([], "no_sources", 0), (["ok", "ok"], "all_on", 2), (["stopped", "stopped"], "all_off", 2), (["ok", "stopped"], "some_off", 1),
            (["ok", "attention"], "wrong", 1), (["ok", "attention", "stopped"], "wrong", 2),
        }) Check(CaptureToday.Headline(healths) == (code, count), $"headline of {string.Join(',', healths)}");

        // From a real store: only this host's streams, and the computer's own source stands for the day.
        var temp = Directory.CreateTempSubdirectory("orisumi-today-");
        try
        {
            var store = new Store(temp.FullName);
            var start = DateTimeOffset.Parse("2026-02-01T00:00:00Z").ToUnixTimeMilliseconds();
            var clock = start + 60 * Minute;
            using (var writer = new SegmentStreamWriter(store.Root, BrowserSchema.Schema, "fixture", clockUtcMs: () => clock))
            {
                writer.Run(run => { run.WriteChannel(clock, "tabs", 1, "notify"); return run.WriteCoverage("history", "read", clock, clock, "read_failed", "point"); });
                clock += 120 * Minute;
                writer.Run(run => { run.WriteChannel(clock, "tabs", 0, reason: "lost"); return run.WriteCoverage("history", "replay", clock, clock, "range_read", null); });
            }
            using (var x = new SegmentStreamWriter(store.Root, XSchema.Schema, "fixture", clockUtcMs: () => clock))
                x.Run(run => run.WriteCoverage("x", "read", clock, clock, "read_failed", "hook"));
            var collector = Collector("browser", "ok", ("running", "", []));
            var status = new CaptureStatus.Status("dev", store.Root, "host", [collector], clock, "ok", null, null, "dev", null);
            var today = CaptureToday.Read(store, status, TimeZoneInfo.Utc);
            Check(today is { Loaded: true, BuildIdentity: "host", ReadFailures: 2, Breaks: 0, RecordedMs: 0 } && today.Day.Start == start, "today from a store");
            Check(today.Collectors.Single() is { ReadFailures: 2 } browser && browser.Channels.Select(channel => channel.Scope).SequenceEqual(["tabs", "history"]), "its channels");
            Check(today.Issues.Single() is { Source: "browser", Code: "read_failed", Scope: "x", Count: 2 }, "the day's latest issues name their source and count all its channels");
            var stopped = CaptureToday.Read(store, status with { Collectors = [collector with { Job = new("browser", false, false, "not_loaded", null, null) }] }, TimeZoneInfo.Utc);
            var orphaned = CaptureToday.Read(store, status with { Collectors = [collector with { Job = new("browser", true, false, "not_loaded", null, null) }] }, TimeZoneInfo.Utc);
            Check(!stopped.Loaded && orphaned.Loaded, "a job left without its supervisor can still be stopped");

            // What the guide for a new installation goes by.
            Check(today is { Extension: null } && today.Collectors.Single().Seen, "a source that has run was seen");
            var fresh = status with { Collectors = [collector with { Run = null, RecentRuns = [] }] };
            var empty = new Store(Path.Combine(temp.FullName, "new"));
            foreach (var one in new[] { store, empty })
            {
                Directory.CreateDirectory(one.BrowserExtension);
                Directory.CreateDirectory(one.State);
            }
            Check(CaptureToday.Read(empty, fresh, TimeZoneInfo.Utc) is { Extension: { Refused: false } extension } unseen && !unseen.Collectors.Single().Seen &&
                extension.Directory == ChromeExtension.DirectoryFor(empty), "an extension that never connected, and where to load it from");
            bool Refused(Store one, long ago)
            {
                File.WriteAllText(one.ExtensionRefused, "");
                File.SetLastWriteTimeUtc(one.ExtensionRefused, DateTimeOffset.FromUnixTimeMilliseconds(clock - ago).UtcDateTime);
                return CaptureToday.Read(one, fresh, TimeZoneInfo.Utc).Extension!.Refused;
            }
            Check(Refused(empty, 30_000) && !Refused(empty, 120_000), "an extension loaded from elsewhere is knocking, then it stopped");
            Check(!Refused(store, 30_000), "while the right one is connected, another copy doesn't matter");
        }
        finally { temp.Delete(recursive: true); }
        Console.WriteLine("ok");

        static string Spans(IEnumerable<long[]> spans) => string.Join(' ', spans.Select(span => $"{span[0] / Minute}-{span[1] / Minute}"));
        static Row At(string scope, string kind, double start, double? end = null, string? detail = null) =>
            new(1, scope, "snapshot", (long)(start * Minute), end is { } stop ? (long)(stop * Minute) : null, kind, detail);
        static Run Ran(long id, double start, double? stop, double? confirmed = null, string? reason = null, string? error = null, string? config = null) =>
            new(id, (long)(start * Minute), null, confirmed is { } at ? (long)(at * Minute) : null, stop is { } end ? (long)(end * Minute) : null, reason, error, config);
        static (string, IReadOnlyDictionary<long, Run>, List<Row>) Stream(string id, Run[] runs, params Row[] rows) => (id, runs.ToDictionary(run => run.Id),
            [.. runs.Select(run => new Row(run.Id, "run", "run", run.Start, run.Stop, run.Reason ?? "unconfirmed", run.Error)), .. rows]);

        static CaptureStatus.CollectorStatus Collector(string name, string health, (string State, string Stream, string[] Problems) live, double began = -60)
        {
            var run = new CaptureStatus.RunStatus(1, 10 * Minute, null, null, null, null, null, live.Stream);
            return new(name, "id", new(live.State, null, (JsonValue?)null), run, 0, health, [.. live.Problems], [run], [], default!, new(name, true, true, live.State, null, null, (long)(began * Minute)));
        }

        CaptureToday.Source Source(string name, (string, IReadOnlyDictionary<long, Run>, List<Row>)[] streams, string state = "capturing", string health = "ok",
            (string State, string Stream, string[] Problems)? live = null, double began = -60) =>
            CaptureToday.ReadSource(Collector(name, health, live ?? (health == "ok" ? "running" : "exited", "", state is "capturing" or "idle" ? [] : [state]), began), day, Now, streams);
    }
}
