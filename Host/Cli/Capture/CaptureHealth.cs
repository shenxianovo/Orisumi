using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Desktop;

namespace Orisumi.Cli.Capture;

internal static class CaptureHealth
{
    private const string NotInstalled = "not_installed";
    private const string NotLoaded = "not_loaded";
    private const string NotRunning = "not_running";
    internal const string Restarting = "restarting";
    private const string RunFailed = "run_failed";
    private const string Stale = "stale";
    private const string DriftBroken = "drift_broken";
    internal const string ChannelDown = "channel_down";
    internal static readonly string[] ProblemCodes = [NotInstalled, NotLoaded, NotRunning, Restarting, RunFailed, Stale, DriftBroken, ChannelDown];

    internal const string Ok = "ok";
    private const string Attention = "attention";
    internal const string Stopped = "stopped";

    internal const long StaleMs = 5 * 60_000;
    internal const long BriefMs = 60_000;
    private static readonly HashSet<string> ExpectedGaps = ["session_paused", "session_inactive", "system_sleep", "no_focused_window"];

    internal static bool IsExpectedGap(string? reason) => reason is not null && ExpectedGaps.Contains(reason);

    internal static string? DownReason(string kind, string? detail, long start, long now) =>
        kind is "unavailable" or "snapshot_timeout" && !IsExpectedGap(detail) && now - start >= BriefMs ? detail ?? kind : null;

    internal static string Overall(IEnumerable<string> healths)
    {
        var all = healths.ToArray();
        return all.Length > 0 && all.All(health => health == Stopped) ? Stopped : all.Any(health => health != Ok) ? Attention : Ok;
    }

    // Read failures are evidence, not health: short AX timeouts happen every hour (see capture/index.mdx).
    internal static (string Health, List<string> Problems) Assess(string name, string? identity, SavedJob job,
        CaptureStatus.RunStatus? run, long now, int broken, IEnumerable<(FactStream Stream, FactStream.Run Run)> open)
    {
        var problems = new List<string>();
        // Registered but not supervised: the Windows supervisor died, or launchd didn't take the job. It is still wanted.
        var wanted = job.Supervised || job.Registered;
        var stopped = identity is not null && !wanted;
        if (identity is null) problems.Add(NotInstalled);
        if (stopped) problems.Add(NotLoaded);
        if (wanted && job.State != "running") problems.Add(NotRunning);
        // A process restarted after a failed exit that has not started a run yet, as when it fails at every start. The
        // browser starts a run only when Chrome connects, so a healthy one can have none.
        if (name != "browser" && job is { State: "running", StartedAtUtcMs: long started } && Failed(job.LastExitCode) &&
            !(run?.StartedAtUtcMs >= started))
            problems.Add(Restarting);
        if (run?.StopReason == "failed") problems.Add(RunFailed);
        if (run is { StoppedAtUtcMs: null } &&
            Math.Max(run.ConfirmedUntilUtcMs ?? run.StartedAtUtcMs, run.StartedAtUtcMs) < now - StaleMs)
            problems.Add(Stale);

        if (broken > 0)
        {
            problems.Add(DriftBroken);
            return (Attention, problems);
        }
        if (problems.Count == 0 && HasDownChannel(name, job, run, now, open)) problems.Add(ChannelDown);
        return (stopped ? Stopped : problems.Count > 0 ? Attention : Ok, problems);
    }

    // Exit codes are numbers, or text such as the signal "Killed: 9".
    private static bool Failed(JsonValue? exit) => exit is not null && exit.ToJsonString() != "0";

    // A run without a stop only belongs to the process that started it. Before its first confirmation
    // the process proves only the latest run, but several browser profiles can be confirming at once.
    internal static bool IsActive(SavedJob job, CaptureStatus.RunStatus? latest, string stream, FactStream.Run run, long now)
    {
        if (job.State != "running" || run.Stop is not null || run.Start < job.StartedAtUtcMs) return false;
        return run.Confirmed is long confirmed ? now - confirmed < StaleMs
            : latest is { StoppedAtUtcMs: null } && latest.Stream == stream && latest.RunId == run.Id && latest.StartedAtUtcMs == run.Start;
    }

    private static bool HasDownChannel(string name, SavedJob job, CaptureStatus.RunStatus? latest, long now,
        IEnumerable<(FactStream Stream, FactStream.Run Run)> open)
    {
        var states = new Dictionary<(string Scope, (string?, string?) Profile), (long At, string? Down)>();
        foreach (var (stream, run) in open)
        {
            if (!IsActive(job, latest, stream.Id, run, now)) continue;
            var profile = name == "browser" ? CaptureCoverage.Profile(run) : default;
            // Rollover carries each open run's last availability. SQLite's single max picks the row
            // with the greatest seq, even when a loss and recovery share the same millisecond.
            using var db = SegmentDb.Open(stream.Paths[^1]);
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT name,at,available,reason,max(seq) FROM channel
                WHERE run=$run AND available IS NOT NULL GROUP BY name
                """;
            command.Parameters.AddWithValue("$run", run.Id);
            using var row = command.ExecuteReader();
            while (row.Read())
            {
                var key = (row.GetString(0), profile);
                var at = row.GetInt64(1);
                if (at > now || states.TryGetValue(key, out var previous) && previous.At >= at) continue;
                var kind = row.GetBoolean(2) ? "available" : "unavailable";
                states[key] = (at, DownReason(kind, row.Text(3), at, now));
            }
        }
        return states.Values.Any(state => state.Down is not null);
    }
}
