using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orisumi.App;

// What `orisumi capture status --json` reports; the CLI decides health, the tray and the window only word it.
// Words and rules follow the macOS app (Host/Platforms/MacOS/App) so both platforms say the same thing.

internal enum Health { Ok, Attention, Stopped, Unavailable }

/// How bad a source's state is, from its problems; decides its dot, symbol and colour in the window.
internal enum Severity { Ok, Stopped, Warning, Failure }

internal sealed class CaptureStatus
{
    public string Instance { get; init; } = "";
    public string Store { get; init; } = "";
    public string? HostVersion { get; init; }
    public long GeneratedAtUtcMs { get; init; }
    public string Health { get; init; } = "unavailable";
    public List<Collector> Collectors { get; init; } = [];
}

internal sealed class Collector
{
    public string Name { get; init; } = "";
    public string? Version { get; init; }
    public string Health { get; init; } = "unavailable";
    public List<string> Problems { get; init; } = [];
    public Agent? Agent { get; init; }
    public Run? Run { get; init; }
    // recent_runs[0] is the CLI's latest run with its database identity.
    internal Run? RunningRun => Agent?.State == "running" && !Problems.Contains("restarting") &&
        RecentRuns.FirstOrDefault() is { StoppedAtUtcMs: null } run ? run : null;

    public List<Run> RecentRuns { get; init; } = [];
    public List<ReadFailure> RecentReadFailures { get; init; } = [];
}

internal sealed class Agent
{
    public string State { get; init; } = "";
    public int? Pid { get; init; }
    /// A number, or a phrase such as "terminated".
    public JsonElement? LastExitCode { get; init; }
}

internal sealed class Run
{
    public string? Database { get; init; }
    public long RunId { get; init; }
    public long StartedAtUtcMs { get; init; }
    public long? ConfirmedUntilUtcMs { get; init; }
    public long? StoppedAtUtcMs { get; init; }
    public string? StopReason { get; init; }
    public string? Error { get; init; }
}

internal sealed class ReadFailure
{
    public long ObservedAtUtcMs { get; init; }
    public string? Scope { get; init; }
    public string Error { get; init; } = "";
}

/// A failed run or read failure; a repeat of the one before it is counted, not listed again.
internal sealed record Issue(long AtUtcMs, string Title, string Text, int Count = 1);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(CaptureStatus))]
internal sealed partial class StatusJson : JsonSerializerContext;

internal static class Presentation
{
    internal const string StopExplanation = "Collectors stay stopped until you start capture again.";

    internal static CaptureStatus Parse(string json) =>
        JsonSerializer.Deserialize(json, StatusJson.Default.CaptureStatus) ?? throw new JsonException("Empty status.");

    internal static Health HealthOf(string value) => value switch
    {
        "ok" => Health.Ok,
        "attention" => Health.Attention,
        "stopped" => Health.Stopped,
        _ => Health.Unavailable,
    };

    internal static Severity SeverityOf(Collector collector)
    {
        if (collector.Problems.Any(problem => problem is "run_failed" or "not_running" or "restarting")) return Severity.Failure;
        if (collector.Problems.Count == 0) return Severity.Ok;
        return collector.Problems.All(problem => problem == "not_loaded") ? Severity.Stopped : Severity.Warning;
    }

    internal static Severity SeverityOf(CaptureStatus status) =>
        status.Collectors.Count == 0 ? Severity.Stopped : status.Collectors.Max(SeverityOf);

    internal static string Title(string? instance) => instance switch
    {
        "prod" => "Orisumi",
        "dev" => "Orisumi Dev",
        null or "" => "Orisumi",
        _ => $"Orisumi ({instance})",
    };

    internal static string DisplayName(string name) => name switch
    {
        "macos" => "macOS",
        "windows" => "Windows",
        "browser" => "Browser",
        "claude" => "Claude Code",
        "codex" => "Codex",
        "antigravity" => "Antigravity",
        _ => string.Join(' ', name.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..])),
    };

    /// One sentence that says what is going on: the window headline, the first menu line and the tooltip.
    internal static string Headline(CaptureStatus status)
    {
        var collectors = status.Collectors;
        var total = collectors.Count;
        if (total == 0) return "No sources installed";
        var unhealthy = collectors.Where(collector => HealthOf(collector.Health) != Health.Ok).ToList();
        var stopped = unhealthy.Where(collector => HealthOf(collector.Health) == Health.Stopped).ToList();
        if (unhealthy.Count == 0) return total == 1 ? $"{DisplayName(collectors[0].Name)} capturing" : $"All {total} sources capturing";
        if (stopped.Count == total) return "Capture stopped";
        if (stopped.Count == unhealthy.Count)
            return stopped.Count == 1 ? $"{DisplayName(stopped[0].Name)} stopped" : $"{stopped.Count} of {total} sources stopped";
        return unhealthy.Count == 1 ? $"{DisplayName(unhealthy[0].Name)} needs attention" : $"{unhealthy.Count} sources need attention";
    }

    /// What a source is doing in a few words ("Capturing", "Not running").
    internal static string Summary(Collector collector, long nowUtcMs)
    {
        if (collector.Problems.FirstOrDefault() is { } problem)
            return problem switch
            {
                "not_loaded" => "Stopped",
                "not_installed" => "Not installed",
                "not_running" => "Not running",
                "restarting" => "Restarting",
                "run_failed" => "Last run failed",
                "drift_broken" => "Source format changed",
                "stale" => Unconfirmed(collector, nowUtcMs),
                _ => Humanized(problem),
            };
        if (collector.Run is not { StoppedAtUtcMs: null })
            // The browser has no open run while Chrome is closed; that is not a problem.
            return collector.Name == "browser" ? "Waiting for Chrome" : "Idle";
        return "Capturing";
    }

    /// Every problem in words, for the header and the expanded row.
    internal static IEnumerable<string> ProblemSentences(Collector collector, long nowUtcMs) =>
        collector.Problems.Select(problem => problem switch
        {
            "not_loaded" => "Stopped",
            "not_installed" => "Not installed · data only",
            "not_running" => ExitText(collector.Agent?.LastExitCode) is { } exit ? $"Not running · {exit}" : "Not running",
            "restarting" => ExitText(collector.Agent?.LastExitCode) is { } exit ? $"Restarting, no run yet · {exit}" : "Restarting, no run yet",
            "run_failed" => collector.Run?.Error?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is { } error
                ? $"Last run failed: {error}" : "Last run failed",
            "drift_broken" => "Source format changed · see orisumi capture drift",
            "stale" => Unconfirmed(collector, nowUtcMs),
            _ => Humanized(problem),
        });

    private static string Unconfirmed(Collector collector, long nowUtcMs) => collector.Run is { } run
        ? $"No confirmation for {Elapsed(run.ConfirmedUntilUtcMs ?? run.StartedAtUtcMs, nowUtcMs)}"
        : "No recent confirmation";

    /// Process and run facts for diagnosing, in one line.
    internal static string Diagnostics(Collector collector, long nowUtcMs)
    {
        List<string> parts = [AgentText(collector), ShortVersion(collector.Version)];
        if (collector.Run is { } run)
        {
            if (run.StoppedAtUtcMs is { } stopped) parts.Add($"last run ended {TimeText(stopped, nowUtcMs)}");
            else
            {
                parts.Add($"run {run.RunId} since {TimeText(run.StartedAtUtcMs, nowUtcMs)}");
                if (run.ConfirmedUntilUtcMs is { } confirmed) parts.Add($"confirmed {Relative(confirmed, nowUtcMs)}");
            }
        }
        return string.Join(" · ", parts);
    }

    internal static string AgentText(Collector collector) => collector.Agent switch
    {
        null => "—",
        { State: "running" } agent => agent.Pid is { } pid ? $"PID {pid}" : "Running",
        { State: "not_loaded" } => "Not loaded",
        var agent => ExitText(agent.LastExitCode) is { } exit ? $"{Humanized(agent.State)} · {exit}" : Humanized(agent.State),
    };

    /// Failed runs and read failures, newest first.
    internal static List<Issue> RecentIssues(Collector collector)
    {
        var runs = collector.RecentRuns.Where(run => run.StopReason == "failed")
            .Select(run => new Issue(run.StoppedAtUtcMs ?? run.StartedAtUtcMs, "Run failed", run.Error ?? "No error recorded"));
        var reads = collector.RecentReadFailures
            .Select(failure => new Issue(failure.ObservedAtUtcMs, failure.Scope is { } scope ? ChannelTitle(scope) : "Read failed", failure.Error));
        var issues = new List<Issue>();
        foreach (var issue in runs.Concat(reads).OrderByDescending(issue => issue.AtUtcMs))
        {
            if (issues.Count > 0 && issues[^1].Title == issue.Title && issues[^1].Text == issue.Text)
                issues[^1] = issues[^1] with { Count = issues[^1].Count + 1 };
            else issues.Add(issue);
        }
        return issues;
    }

    /// The other version the collectors run, when it differs from the host's. Every component's version ends in its own
    /// identity (`5.3.1+<tree>`), so only the part before it is compared. `orisumi-dev deploy` can release the host alone,
    /// so this is information, not a problem.
    internal static string? CollectorVersionNote(CaptureStatus status)
    {
        var host = status.HostVersion is { } version ? Release(version) : null;
        var versions = status.Collectors.Select(collector => collector.Version).OfType<string>().Select(Release)
            .Where(release => release != host).Distinct().ToList();
        return versions.Count switch
        {
            0 => null,
            1 => $"collectors {versions[0]}",
            _ => $"collectors on {versions.Count} other versions",
        };

        static string Release(string version) => version.Split('+')[0];
    }

    /// Whether capture is set up to run, judged from problems, not the process state: with the Windows supervisor
    /// down the state reads `not_loaded` while the source is still wanted (`not_running`), and Stop must stay available.
    internal static bool AnyLoaded(CaptureStatus status) =>
        status.Collectors.Any(collector => collector.Agent is not null &&
            !collector.Problems.Contains("not_loaded") && !collector.Problems.Contains("not_installed"));

    /// Order of channels in an expanded source: what you did first, then the devices and the session around it.
    internal static readonly string[] ChannelOrder =
    [
        "applications", "windows", "taskbar_windows", "window_title", "window_focus", "input", "afk",
        "audio_output", "microphone", "camera", "screen_lock", "user_session", "display_sleep", "system_sleep",
        "clock", "time_zone", "browser", "tabs", "history", "bookmarks", "downloads",
    ];

    internal static string ChannelTitle(string scope) => scope switch
    {
        "applications" => "Apps",
        "windows" => "Windows",
        "taskbar_windows" => "Taskbar windows",
        "window_title" => "Window titles",
        "window_focus" => "Window focus",
        "input" => "Keyboard & mouse",
        "afk" => "Away from keyboard",
        "audio_output" => "Audio output",
        "screen_lock" => "Screen lock",
        "user_session" => "User session",
        "display_sleep" => "Display sleep",
        "system_sleep" => "System sleep",
        "time_zone" => "Time zone",
        "foreground" => "Foreground",
        "project_logs" => "Project logs",
        "rollout" => "Session logs",
        _ => Humanized(scope),
    };

    /// A number means an exit code; anything else is already a phrase.
    internal static string? ExitText(JsonElement? code) => code switch
    {
        { ValueKind: JsonValueKind.Number } number => $"exited with code {number.GetRawText()}",
        { ValueKind: JsonValueKind.String } text => text.GetString(),
        _ => null,
    };

    /// "42s", "5m", "1h 5m", "2d 3h": the two largest units, like the macOS app.
    internal static string Elapsed(long fromUtcMs, long toUtcMs)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, toUtcMs - fromUtcMs));
        if (span.TotalSeconds < 60) return $"{(int)span.TotalSeconds}s";
        var parts = new List<string>();
        if (span.Days > 0) parts.Add($"{span.Days}d");
        if (span.Hours > 0) parts.Add($"{span.Hours}h");
        if (span.Minutes > 0) parts.Add($"{span.Minutes}m");
        return string.Join(' ', parts.Take(2));
    }

    internal static string Relative(long utcMs, long nowUtcMs) => nowUtcMs - utcMs < 1000 ? "now" : $"{Elapsed(utcMs, nowUtcMs)} ago";

    internal static DateTimeOffset Local(long utcMs) => DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToLocalTime();

    internal static string ClockText(long utcMs) => Local(utcMs).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// Clock time today, date and time otherwise.
    internal static string TimeText(long utcMs, long nowUtcMs) => Local(utcMs).Date == Local(nowUtcMs).Date
        ? ClockText(utcMs) : Local(utcMs).ToString("MMM d HH:mm", CultureInfo.InvariantCulture);

    internal static string AbsoluteText(long utcMs) => Local(utcMs).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// "5.3.1 (69953d2)" for a release with its revision.
    internal static string ShortVersion(string? version)
    {
        if (version is null) return "—";
        var separator = version.LastIndexOf('+');
        if (separator < 0) return version;
        var revision = version[(separator + 1)..];
        return revision.Length > 0 && revision.All(Uri.IsHexDigit) ? $"{version[..separator]} ({revision[..Math.Min(7, revision.Length)]})" : version;
    }

    /// Turns codes such as `permission_denied` into "Permission denied".
    internal static string Humanized(string code)
    {
        var known = code switch
        {
            "permission_denied" => "Permission denied",
            "permission_granted" => "Permission granted",
            "listener_unavailable" => "Listener unavailable",
            "listener_started" => "Listening",
            "snapshot_received" or "sample_received" => "Reading",
            "read_failed" => "Read failed",
            "focus_unavailable" => "Focus unreadable",
            "no_foreground_application" => "No foreground app",
            "service_restarted" => "Service restarted",
            "method_selected" => "Method selected",
            "snapshot_timeout" => "Snapshot timed out",
            "reconciliation_changed" => "Reconciled",
            "delivery_rejected" => "Delivery rejected",
            "range_read" => "Read history",
            "not_loaded" => "Not loaded",
            // The Windows supervisor's state between a collector's exit and its restart; launchd says "spawn scheduled".
            "waiting" or "spawn scheduled" => "Restarting",
            _ => null,
        };
        if (known is not null) return known;
        var words = code.Replace('_', ' ');
        return words.Length == 0 ? words : char.ToUpperInvariant(words[0]) + words[1..];
    }
}
