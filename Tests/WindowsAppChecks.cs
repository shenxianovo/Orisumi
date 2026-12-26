#!/usr/bin/env dotnet
#:include ../Host/Platforms/Windows/AppCore/*.cs
#:property AssemblyName=WindowsAppChecks
#:property PublishAot=false
#:property AllowUnsafeBlocks=true

using Orisumi.App;

// Where the tray finds the CLI and the instance.
if (OperatingSystem.IsWindows())
{
    var installed = AppConfiguration.Parse([], @"C:\Users\me\AppData\Local\Orisumi-dev\app\host\orisumi-app.exe");
    Check(installed == new AppConfiguration(@"C:\Users\me\AppData\Local\Orisumi-dev\app\host\orisumi.exe",
        @"C:\Users\me\AppData\Local\Orisumi-dev", true), "installed tray reads the CLI and store around it");
    Check(installed.Executable == @"C:\Users\me\AppData\Local\Orisumi-dev\app\host\orisumi-app.exe", "relaunch uses the installed path");
    var checkout = AppConfiguration.Parse(["--cli", @"C:\h\orisumi.exe", "--store", @"C:\s"], @"E:\Code\Orisumi\bin\orisumi-app.exe");
    Check(checkout == new AppConfiguration(@"C:\h\orisumi.exe", @"C:\s", false), "options pick the host and store");
    Check(!AppConfiguration.Parse(["--store", @"C:\s"], @"C:\s\app\host\orisumi-app.exe").Installed, "options mean not installed");
    foreach (var arguments in new string[][] { [], ["--cli"], ["--cli", "a", "--cli", "b"], ["--other", "x"] })
        Check(Throws(() => AppConfiguration.Parse(arguments, @"E:\Code\Orisumi\bin\orisumi-app.exe")), $"rejects [{string.Join(' ', arguments)}] from a checkout");
}

// Words, matching the macOS app.
Check(Presentation.Title("prod") == "Orisumi" && Presentation.Title("dev") == "Orisumi Dev" && Presentation.Title("lab") == "Orisumi (lab)", "titles");
Check(Presentation.DisplayName("claude") == "Claude Code" && Presentation.DisplayName("windows") == "Windows" &&
    Presentation.DisplayName("some_source") == "Some Source", "display names");
Check(Presentation.Elapsed(0, 42_000) == "42s" && Presentation.Elapsed(0, 5 * 60_000 + 3_000) == "5m" &&
    Presentation.Elapsed(0, 65 * 60_000) == "1h 5m" && Presentation.Elapsed(0, (51 * 60 + 7) * 60_000) == "2d 3h", "elapsed");

var status = Presentation.Parse("""
    {"instance":"dev","display_version":"dev · 1234abcd","host_identity":"1234abcd5678","generated_at_utc_ms":1000000,"health":"attention","collectors":[
      {"name":"browser","health":"ok","problems":[],"agent":{"state":"running","pid":1,"last_exit_code":null},"run":null},
      {"name":"claude","health":"ok","problems":[],"agent":{"state":"running"},"run":{"run_id":3,"started_at_utc_ms":1,"stopped_at_utc_ms":null}},
      {"name":"codex","health":"attention","problems":["stale"],"agent":{"state":"running","last_exit_code":"terminated"},
       "run":{"run_id":4,"started_at_utc_ms":1,"confirmed_until_utc_ms":700000,"stopped_at_utc_ms":null},"read_failures_last_hour":0},
      {"name":"windows","health":"stopped","problems":["not_loaded"],"agent":{"state":"not_loaded"},"run":null}]}
    """);
Check(status.HostIdentity == "1234abcd5678" && status.DisplayVersion == "dev · 1234abcd" && Presentation.HealthOf(status.Health) == Health.Attention, "parses the status");
Check(Presentation.Summary(status.Collectors[0], status.GeneratedAtUtcMs) == "Waiting for browser", "browser without a run waits");
Check(Presentation.Summary(status.Collectors[1], status.GeneratedAtUtcMs) == "Capturing", "open run captures");
Check(Presentation.Summary(status.Collectors[2], status.GeneratedAtUtcMs) == "No confirmation for 5m", "stale says for how long");
Check(Presentation.Summary(status.Collectors[3], status.GeneratedAtUtcMs) == "Stopped", "not loaded is stopped");
Check(Presentation.Headline(status) == "2 sources need attention", "headline counts sources that aren't fine");
Check(Presentation.AnyLoaded(status), "a running agent counts as loaded");

CaptureStatus With(params (string Name, string Health, string State)[] collectors) => new()
{
    Health = "ok",
    Collectors = [.. collectors.Select(c => new Collector
        { Name = c.Name, Health = c.Health, Problems = c.Health == "stopped" ? ["not_loaded"] : [], Agent = new() { State = c.State } })],
};
Check(Presentation.Headline(With()) == "No sources installed", "no sources");
Check(Presentation.Headline(With(("claude", "ok", "running"))) == "Claude Code capturing", "one source");
Check(Presentation.Headline(With(("claude", "ok", "running"), ("codex", "ok", "running"))) == "All 2 sources capturing", "all capturing");
var stopped = With(("claude", "stopped", "not_loaded"), ("codex", "stopped", "not_loaded"));
Check(Presentation.Headline(stopped) == "Capture stopped" && !Presentation.AnyLoaded(stopped), "all stopped");
Check(Presentation.Headline(With(("claude", "stopped", "not_loaded"), ("codex", "ok", "running"))) == "Claude Code stopped", "one stopped");
// The supervisor is down: its sources read `not_loaded` but are still wanted, and Stop must stay available.
var orphaned = new CaptureStatus { Collectors = [new() { Name = "claude", Health = "attention", Problems = ["not_running"], Agent = new() { State = "not_loaded" } }] };
Check(Presentation.AnyLoaded(orphaned), "a wanted source counts as loaded while the supervisor is down");

// What the window adds: the full status, words for problems, and the day's lanes from coverage.
var full = Presentation.Parse("""
    {"instance":"dev","store":"C:\\s","display_version":"5.3.1","host_identity":"abcdef0123","generated_at_utc_ms":1000000,"health":"attention","collectors":[
      {"name":"claude","identity":"abcdef0123","health":"attention","problems":["not_running"],
       "agent":{"state":"exited","pid":null,"last_exit_code":3},"run":null,
       "recent_runs":[{"stream":"c","run_id":2,"started_at_utc_ms":1,"stopped_at_utc_ms":500000,"stop_reason":"failed","error":"disk full"},
                      {"stream":"c","run_id":1,"started_at_utc_ms":1,"stopped_at_utc_ms":400000,"stop_reason":"failed","error":"disk full"}],
       "recent_read_failures":[{"stream":"c","observed_at_utc_ms":600000,"run_id":2,"scope":"window_title","error":"denied"}]},
      {"name":"codex","identity":"1234567890","health":"ok","problems":[],
       "agent":{"state":"running","pid":42,"last_exit_code":"terminated"},
       "run":{"run_id":7,"started_at_utc_ms":1,"confirmed_until_utc_ms":940000,"stopped_at_utc_ms":null}}]}
    """);
var claude = full.Collectors[0];
Check(claude.RecentRuns[0].Stream == "c", "status run stream");
Check(full.Store == @"C:\s" && Presentation.SeverityOf(claude) == Severity.Failure && Presentation.SeverityOf(full) == Severity.Failure, "severity from problems");
Check(Presentation.ProblemSentences(claude, 1000000).Single() == "Not running · exited with code 3", "a numeric exit code is worded");
Check(Presentation.AgentText(new Collector { Agent = new() { State = "waiting" } }) == "Restarting", "a collector waiting to restart says so");
Check(Presentation.AgentText(full.Collectors[1]) == "PID 42" && Presentation.ExitText(full.Collectors[1].Agent!.LastExitCode) == "terminated",
    "a phrase stays a phrase");
var issues = Presentation.RecentIssues(claude);
Check(issues.Count == 2 && issues[0].Title == "Window titles" && issues[1] is { Title: "Run failed", Text: "disk full", Count: 2, AtUtcMs: 500000 },
    "issues are newest first and a repeat is counted");
Check(Presentation.Diagnostics(full.Collectors[1], 1000000).EndsWith("· confirmed 1m ago", StringComparison.Ordinal), "diagnostics say when the run was confirmed");
foreach (var (instance, version, text) in new[]
{
    ("prod", "7.0.0", "prod · Orisumi 7.0.0"),
    ("dev", "dev · 1234abcd", "Orisumi dev · 1234abcd"),
    ("dev", "6.12.0 (local · 1234abcd)", "dev · Orisumi 6.12.0 (local · 1234abcd)"),
    ("lab", "dev · 1234abcd", "lab · Orisumi dev · 1234abcd"),
})
    Check(Presentation.VersionText(new() { Instance = instance, DisplayVersion = version }) == text, $"the footer reads {text}");

var (dayStart, dayEnd) = Timeline.Day(1796000000000);
Check(Presentation.Local(dayStart).TimeOfDay == TimeSpan.Zero && dayStart <= 1796000000000 && 1796000000000 < dayEnd &&
    Presentation.Local(dayEnd).TimeOfDay == TimeSpan.Zero, "the day runs from local midnight to the next");
const long Minute = 60_000;
var noon = dayStart + 12 * 60 * Minute;
long Clock(int minutes) => dayStart + minutes * Minute;
string Mode(string evidence) => evidence is "completed" or "failed" or "unconfirmed" ? "run" : "channel";
string Row(string scope, string evidence, long started, long? stopped, long? run, long? confirmed = null, string? detail = null, string? profile = null) =>
    $$"""{"scope":"{{scope}}","mode":"{{Mode(evidence)}}","started_at_utc_ms":{{started}},"stopped_at_utc_ms":{{stopped?.ToString() ?? "null"}},"evidence":"{{evidence}}","detail":{{(detail is null ? "null" : $"\"{detail}\"")}},"run_id":{{run?.ToString() ?? "null"}},"confirmed_until_utc_ms":{{confirmed?.ToString() ?? "null"}},"profile_id":{{(profile is null ? "null" : $"\"{profile}\"")}}}""";
var coverage = Timeline.Parse($$"""
    {"sources":[
      {"source":"windows","stream":"a","this_host":true,"evidence":[
        {{Row("windows", "completed", dayStart - 60 * Minute, Clock(300), 1)}},
        {{Row("windows", "failed", Clock(300) + 30_000, Clock(360), 2, detail: "crashed")}},
        {{Row("windows", "unconfirmed", Clock(600), null, 3, confirmed: noon - Minute)}},
        {{Row("window_title", "available", Clock(600), null, 3)}},
        {{Row("window_title", "unavailable", Clock(650), Clock(660), 3, detail: "elevated_window")}},
        {{Row("input", "unavailable", Clock(700), null, 3, detail: "listener_unavailable")}},
        {{Row("afk", "unavailable", Clock(610), Clock(620), 3, detail: "session_paused")}},
        {{Row("afk", "unavailable", Clock(630), Clock(640), 3, detail: "system_sleep")}},
        {{Row("afk", "unavailable", Clock(645), Clock(648), 3, detail: "session_inactive")}},
        {{Row("window_title", "unavailable", Clock(670), Clock(671), 3, detail: "no_focused_window")}},
        {{Row("foreground", "read_failed", Clock(400), Clock(400), 2, detail: "denied")}}]},
      {"source":"windows","stream":"b","this_host":false,"evidence":[
        {{Row("windows", "completed", Clock(0), Clock(700), 9)}}]},
      {"source":"codex","stream":"c","this_host":true,"evidence":[
        {{Row("codex", "unconfirmed", Clock(100), null, 4, confirmed: Clock(200))}},
        {{Row("current_state", "observed", Clock(100), null, 4)}}]},
      {"source":"browser","stream":"d","this_host":true,"evidence":[
        {{Row("tabs", "available", Clock(500), null, null, profile: "98e194ef-42e9-4ef7-a50f-99fec435383f")}}]}]}
    """);
Check(coverage.Sources[0].Stream == "a", "coverage source stream");
var lane = Timeline.SourceLane(coverage, "windows", dayStart, dayEnd, noon);
var on = lane.Where(mark => mark.Kind == MarkKind.On).ToList();
Check(on.Count == 2 && on[0].Start == dayStart && on[0].End == Clock(360) && on[0].Help == "00:00 – 06:00 · 6h",
    $"runs that touch within a minute join and clip to the day: {string.Join(", ", on)}");
Check(on[1].Start == Clock(600) && on[1].End == noon && on[1].Help.Contains("– now", StringComparison.Ordinal), "a recently confirmed run reaches now");
Check(lane.Single(mark => mark.Kind == MarkKind.Failure) is { Start: var failed } && failed == Clock(360), "a failed run ends with a failure tick");
Check(lane.Single(mark => mark.Kind == MarkKind.Warning) is { Start: var warned, Help: var warning } && warned == Clock(400) &&
    warning.EndsWith("\nForeground\ndenied", StringComparison.Ordinal), "a read failure is a warning tick naming its channel");
Check(!lane.Any(mark => mark.Start == Clock(0) && mark.End == Clock(700)), "another device's copy isn't drawn");
var codexLane = Timeline.SourceLane(coverage, "codex", dayStart, dayEnd, noon);
Check(codexLane.Single() is { Start: var codexStart, End: var codexEnd } && codexStart == Clock(100) && codexEnd == Clock(200),
    "a run unconfirmed for longer than the stale limit ends where it was last confirmed");
var channels = Timeline.ChannelLanes(coverage, "windows", dayStart, noon);
Check(string.Join(",", channels.Select(item => item.Scope)) == "window_title,input", "channels in their order; a locked, sleeping or paused session leaves no lane");
Check(channels[0].CurrentProblem is null && channels[0].Marks.Count(mark => mark.Kind == MarkKind.Warning) == 1 &&
    channels[0].Marks.Where(mark => mark.Kind == MarkKind.On).Max(mark => mark.End) == noon, "an open available row lasts as long as its run");
Check(channels[1].CurrentProblem == "Keyboard & mouse: Listener unavailable since 11:40", $"a channel still down is a current problem since it went down: {channels[1].CurrentProblem}");
var fine = Presentation.Parse("""{"collectors":[{"name":"windows","health":"ok"},{"name":"codex","health":"ok"}]}""");
Check(Timeline.SeverityOf(fine.Collectors[0], channels) == Severity.Warning && Timeline.SeverityOf(fine.Collectors[1], []) == Severity.Ok,
    "a source with a channel down needs attention");
Check(Timeline.Headline(fine, collector => collector.Name == "windows" ? channels : []) == "Windows needs attention" &&
    Timeline.Headline(fine, _ => []) == "All 2 sources capturing", "the headline counts sources with a channel down");
var mixed = Presentation.Parse("""{"collectors":[{"name":"windows","health":"ok"},{"name":"codex","health":"attention","problems":["not_running"]}]}""");
Check(Timeline.Headline(mixed, collector => collector.Name == "windows" ? channels : []) == "2 sources need attention",
    "a source that failed and one with a channel down are both counted");
var tabs = Timeline.ChannelLanes(coverage, "browser", dayStart, noon).Single();
Check(tabs.Name == "Tabs · Profile 98e194ef", "a browser profile is named by its id");

// The portable part also runs on macOS, against the same code that WinUI calls.
var failures = new List<string>();
void Expect(bool holds, string message) { if (!holds) failures.Add(message); }
SourceEvidence Source(string stream, params EvidenceRow[] rows) =>
    new() { Source = "browser", ThisHost = true, Stream = stream, Evidence = [.. rows] };
EvidenceRow Event(string scope, string kind, long at, long? end = null, long? confirmed = null) =>
    new() { Scope = scope, Mode = Mode(kind), Kind = kind, RunId = 1, StartedAtUtcMs = at, StoppedAtUtcMs = end, ConfirmedUntilUtcMs = confirmed };
List<Lane> EdgeLanes(params SourceEvidence[] sources) =>
    Timeline.ChannelLanes(new() { Sources = [.. sources] }, sources[0].Source, 0, 1000000);
var open = Event("browser", "unconfirmed", 1, confirmed: 999999);
var available = Event("input", "available", 20, 20);
var down = Event("input", "unavailable", 20);
foreach (var pair in new[] { new[] { available, down }, new[] { down, available } })
    Expect(EdgeLanes(new SourceEvidence { Source = "windows", Stream = "a", ThisHost = true,
        Evidence = [Event("windows", "unconfirmed", 1, confirmed: 999999), .. pair] }).Single().CurrentProblem is not null, "same-millisecond disconnect");
var timeout = Event("tabs", "snapshot_timeout", 20);
Expect(EdgeLanes(Source("a", open, timeout, Event("tabs", "delivery_rejected", 30, 30))).Single().CurrentProblem is not null,
    "open timeout followed by closed event");
var killed = new CoverageReport { Sources = [Source("a", Event("browser", "unconfirmed", 1))] };
Expect(Timeline.SourceLane(killed, "browser", 0, 86400000, 1000000).Count == 0, "killed before first confirmation");
Collector BeforeConfirmation(string state, string stream, params string[] problems)
{
    var run = new Run { Stream = stream, RunId = 1, StartedAtUtcMs = 1 };
    return new Collector { Name = "browser", Agent = new Agent { State = state }, RecentRuns = [run], Run = run, Problems = [.. problems] };
}
Expect(Timeline.SourceLane(killed, "browser", 0, 86400000, 1000000, BeforeConfirmation("running", "a")).Single().End == 1000000,
    "the status run can reach now before its first confirmation");
foreach (var inactive in new[] { BeforeConfirmation("waiting", "a"), BeforeConfirmation("running", "b"), BeforeConfirmation("running", "a", "restarting") })
    Expect(Timeline.SourceLane(killed, "browser", 0, 86400000, 1000000, inactive).Count == 0, "only the active stream and run");
Expect(EdgeLanes(Source("a", Event("browser", "unconfirmed", 1, confirmed: 500), timeout),
    Source("b", Event("browser", "completed", 1, 800))).Single().Marks.Single().End == 500, "run end belongs to stream");
var eastern = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Eastern Standard Time" : "America/New_York");
foreach (var (date, hours, untilSix) in new[] { ("2026-03-08T12:00:00Z", 23, 5), ("2026-11-01T12:00:00Z", 25, 7) })
{
    var (start, end) = Timeline.Day(DateTimeOffset.Parse(date).ToUnixTimeMilliseconds(), eastern);
    Expect(end - start == hours * 3600000, "DST day length");
    foreach (var hour in new[] { 6, 12, 18 })
        Expect(Math.Abs(Timeline.TickFraction(hour, start, end, eastern) - (untilSix + hour - 6.0) / hours) < 0.000001,
            $"{date} {hour}:00 tick");
    Expect(Timeline.CoverageInterval(end - 250, eastern) == TimeSpan.FromMilliseconds(250), "coverage poll at midnight");
    Expect(Timeline.CoverageInterval(end, eastern) == TimeSpan.FromMinutes(1), "normal polling resumes");
}
// Havana repeats midnight on the fall transition. The day includes both occurrences.
var havana = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Cuba Standard Time" : "America/Havana");
var firstMidnight = DateTimeOffset.Parse("2020-11-01T04:00:00Z").ToUnixTimeMilliseconds();
var repeatedDay = Timeline.Day(firstMidnight + 30 * Minute, havana);
Expect(repeatedDay.Start == firstMidnight && repeatedDay.End - repeatedDay.Start == 25 * 3600000, "first occurrence of repeated midnight");
Expect(Timeline.TickFraction(0, repeatedDay.Start, repeatedDay.End, havana) == 0, "midnight tick at start");
if (failures.Count > 0) throw new Exception(string.Join("\n", failures));
if (!OperatingSystem.IsWindows()) { Console.WriteLine("Window timeline checks passed."); return; }

// The icon: colour, faded gray, the attention dot and the instance tag.
var mascot = Path.GetFullPath("Host/Platforms/Windows/App/Icon/AppIcon.png");
using (var plain = new TrayIcons(mascot, tagged: false))
using (var tagged = new TrayIcons(mascot, tagged: true))
{
    foreach (var size in new[] { 16, 20, 24, 32 })
    {
        var ok = plain.Render(Health.Ok, size);
        var faded = plain.Render(Health.Stopped, size);
        var attention = plain.Render(Health.Attention, size);
        var tag = tagged.Render(Health.Ok, size);
        Check(ok.Length == size * size * 4, $"{size}px has every pixel");
        // Pixels, not one spot: the middle of the mascot is her white hair.
        var pixels = Enumerable.Range(0, size * size).Select(i => i * 4).ToList();
        Check(pixels.Any(i => ok[i + 3] == 255 && Math.Max(ok[i], Math.Max(ok[i + 1], ok[i + 2])) - Math.Min(ok[i], Math.Min(ok[i + 1], ok[i + 2])) > 100),
            $"{size}px keeps colour");
        Check(pixels.All(i => faded[i] == faded[i + 1] && faded[i + 1] == faded[i + 2] && faded[i + 3] <= 141), $"{size}px fades to translucent gray");
        var dot = (int)(size - 3.5 * size / 16.0); // the dot's centre, lower right
        var corner = (dot * size + dot) * 4;
        Check(attention[corner + 2] > 200 && attention[corner + 1] is > 100 and < 190 && attention[corner] < 80, $"{size}px dot is orange: {Px(attention, corner)}");
        var unit = size / 16.0;
        int At(double x, double y) => ((int)(y * unit) * size + (int)(x * unit)) * 4;
        var indigo = At(1.6, 4.5);
        Check(tag[indigo + 2] < 120 && tag[indigo] > 170, $"{size}px tag is indigo: {Px(tag, indigo)}");
        var letter = At(3.6, 4.5);
        Check(tag[letter] > 200 && tag[letter + 1] > 200 && tag[letter + 2] > 200, $"{size}px tag has a white D: {Px(tag, letter)}");
        var stoppedTag = tagged.Render(Health.Stopped, size);
        Check(stoppedTag[indigo + 3] > 200, $"{size}px tag stays visible when stopped: {Px(stoppedTag, indigo)}");
        Check(plain.Get(Health.Attention, size) != 0, $"{size}px makes an icon");
    }
}

// Installing a host moves the running tray's directory away; an icon file held open would block the move.
var moving = Directory.CreateTempSubdirectory("orisumi-app-check-");
try
{
    var host = Path.Combine(moving.FullName, "host");
    Directory.CreateDirectory(host);
    File.Copy(mascot, Path.Combine(host, "AppIcon.png"));
    using var running = new TrayIcons(Path.Combine(host, "AppIcon.png"), tagged: false);
    running.Get(Health.Ok, 16);
    Directory.Move(host, Path.Combine(moving.FullName, "retired"));
    running.Get(Health.Stopped, 24);
}
finally { moving.Delete(recursive: true); }

Console.WriteLine("Windows app checks passed.");

static string Px(byte[] pixels, int index) => $"BGRA {pixels[index]},{pixels[index + 1]},{pixels[index + 2]},{pixels[index + 3]}";

static bool Throws(Action action)
{
    try { action(); return false; }
    catch (ArgumentException) { return true; }
}

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
