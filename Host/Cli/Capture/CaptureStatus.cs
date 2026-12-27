using Orisumi.Desktop;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Cli.Capture;

internal static partial class CaptureStatus
{
    private const string Ok = "ok";
    private const string Attention = "attention";
    private const string Stopped = "stopped";
    private const int RecentRunLimit = 5;
    private const int RecentFailureLimit = 10;

    internal static async Task Write(Instance instance, ICollectorJobs jobs, bool json, TextWriter output,
        CancellationToken token, string? baseDirectory = null)
    {
        var status = await Read(instance, jobs, token, baseDirectory);
        if (json)
            output.WriteLine(JsonSerializer.Serialize(status, StatusJson.Default.Status));
        else
            WriteText(status, output);
    }

    internal static async Task<Status> Read(Instance instance, ICollectorJobs jobs, CancellationToken token, string? baseDirectory = null)
    {
        var store = instance.Store;
        var manifest = ReleaseManifest.ReadInstalled(store);
        var identities = manifest is null
            ? (await CollectorPrograms.Read(store.Root, token, baseDirectory)).ToDictionary(
                program => program.Description.Name, program => program.Description.Identity, StringComparer.Ordinal)
            : manifest.Components.Where(item => item.Key != "host" && Platforms.Runs(item.Key, Platforms.CurrentRid)).ToDictionary(
                item => item.Key, item => item.Value.Identity, StringComparer.Ordinal);
        var host = HostIdentity.Read();
        // Sync brings other devices' sources; only those this host wrote are collectors here.
        var streams = store.FactSources().SelectMany(source => FactStream.Read(store, source)
            .Where(s => s.Host.IsThisHost(host)).Select(stream => (source, stream))).ToLookup(p => SourceCollectors.Of(p.source));
        var snapshot = await jobs.Status(identities.Keys.Concat(streams.Select(group => group.Key)), token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var collectors = new List<CollectorStatus>();
        foreach (var (name, job) in snapshot.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!store.CollectorEnabled(name) && !job.Supervised) continue;
            var agent = new AgentStatus(job.State, job.Pid, job.LastExitCode);
            var drift = new CaptureDrift(now);
            var (runs, failures, recentFailures) = ReadHistory(streams[name], now - 3_600_000, now, drift);
            var counts = drift.OpenCounts();
            var run = runs.FirstOrDefault() is { } latest ? latest with { Stream = null } : null;
            var identity = identities.GetValueOrDefault(name);
            var (health, problems) = Assess(name, identity, job, run, now, counts.Broken);
            collectors.Add(new(name, identity, agent, run, failures, health, problems, runs, recentFailures, counts, job));
        }

        var overallHealth = Overall(collectors.Select(collector => collector.Health));
        var source = manifest?.Source;
        var deployment = source is null ? null : new DeploymentSource(source.Branch, source.Commit, source.Clean);
        var hostIdentity = manifest?.Components.GetValueOrDefault("host")?.Identity ?? Commands.HostBuild;
        return new Status(instance.Name, store.Root, hostIdentity, collectors, now, overallHealth,
            manifest?.Version, manifest?.Channel, ShowVersion.Display(manifest, Commands.HostBuild), deployment);
    }

    internal static string Overall(IEnumerable<string> healths)
    {
        var all = healths.ToArray();
        return all.Length > 0 && all.All(health => health == Stopped) ? Stopped : all.Any(health => health != Ok) ? Attention : Ok;
    }

    // Read failures are evidence, not health: short AX timeouts happen every hour (see capture/index.mdx).
    private static (string Health, List<string> Problems) Assess(string name, string? identity, SavedJob job, RunStatus? run, long now, int broken)
    {
        var problems = new List<string>();
        // Registered but not supervised: the Windows supervisor died, or launchd didn't take the job. It is still wanted.
        var wanted = job.Supervised || job.Registered;
        var stopped = identity is not null && !wanted;
        if (identity is null) problems.Add("not_installed");
        if (stopped) problems.Add("not_loaded");
        if (wanted && job.State != "running") problems.Add("not_running");
        // A process restarted after a failed exit that has not started a run yet, as when it fails at every start. The
        // browser starts a run only when Chrome connects, so a healthy one can have none.
        if (name != "browser" && job is { State: "running", StartedAtUtcMs: long started } && Failed(job.LastExitCode) &&
            !(run?.StartedAtUtcMs >= started))
            problems.Add("restarting");
        if (run?.StopReason == "failed") problems.Add("run_failed");
        if (run is { StoppedAtUtcMs: null } &&
            Math.Max(run.ConfirmedUntilUtcMs ?? run.StartedAtUtcMs, run.StartedAtUtcMs) < now - 300_000)
            problems.Add("stale");

        if (broken > 0)
        {
            problems.Add("drift_broken");
            return (Attention, problems);
        }
        return (stopped ? Stopped : problems.Count > 0 ? Attention : Ok, problems);
    }

    // Exit codes are numbers, or text such as the signal "Killed: 9".
    private static bool Failed(JsonValue? exit) => exit is not null && exit.ToJsonString() != "0";

    private static (RunStatus[] Runs, long Failures, ReadFailure[] RecentFailures) ReadHistory(
        IEnumerable<(string Source, FactStream Stream)> streams, long after, long now, CaptureDrift drift)
    {
        var runs = new List<RunStatus>();
        var recent = new List<(long Seq, ReadFailure Failure)>();
        long failures = 0;
        foreach (var (source, stream) in streams)
        {
            var history = stream.Runs();
            drift.Read(source, stream, history);
            // Only the primary stream determines the collector heartbeat.
            if (source != SourceCollectors.Of(source))
            {
                foreach (var row in SegmentRows.Read(stream.Paths,
                    "SELECT count(*) FROM _coverage WHERE evidence='read_failed' AND start_at BETWEEN $from AND $to", after, now))
                    failures += row.GetInt64(0);
                continue;
            }
            runs.AddRange(history.Values.Select(r => new RunStatus(r.Id, r.Start, r.Identity, r.Confirmed,
                r.Stop, r.Reason, r.Error, stream.Id)));
            foreach (var path in stream.Paths)
            {
                // Count and list failures from the same SQLite snapshot.
                var first = true;
                foreach (var r in SegmentRows.Read([path], $"""
                    SELECT seq,start_at,run,scope,detail,
                        (SELECT count(*) FROM _coverage WHERE evidence='read_failed' AND start_at >= $from AND start_at <= $to)
                    FROM _coverage WHERE evidence='read_failed' ORDER BY start_at DESC,seq DESC LIMIT {RecentFailureLimit}
                    """, after, now))
                {
                    if (first) failures += r.GetInt64(5);
                    first = false;
                    recent.Add((r.GetInt64(0), new(r.GetInt64(1), r.GetInt64(2), r.Text(3), r.Text(4) ?? "", stream.Id)));
                }
            }
        }
        return (runs.OrderByDescending(r => r.StartedAtUtcMs).ThenBy(r => r.Stream, StringComparer.Ordinal).ThenByDescending(r => r.RunId).Take(RecentRunLimit).ToArray(), failures,
            recent.OrderByDescending(r => r.Failure.ObservedAtUtcMs).ThenByDescending(r => r.Seq)
                .Take(RecentFailureLimit).Select(r => r.Failure).ToArray());
    }

    private static void WriteText(Status status, TextWriter output)
    {
        output.WriteLine($"{status.Instance} ({status.Store}) Orisumi {status.DisplayVersion}, health {status.Health}");
        foreach (var collector in status.Collectors)
        {
            var agent = collector.Agent;
            var process = agent.Pid is int pid ? $" (pid {pid})"
                : agent.LastExitCode is { } exit ? $" (last exit {exit})" : "";
            var run = collector.Run;
            var capture = run is null ? "no run" : FormattableString.Invariant(
                $"started {DateTimeOffset.FromUnixTimeMilliseconds(run.StartedAtUtcMs):yyyy-MM-ddTHH:mm:ss'Z'}, confirmed {Confirmed(run.ConfirmedUntilUtcMs, status.GeneratedAtUtcMs)}");
            if (run?.StoppedAtUtcMs is not null) capture += $", stopped ({run.StopReason})";
            var problems = collector.Problems.Count > 0 ? $" [{string.Join(", ", collector.Problems)}]" : "";
            output.WriteLine($"  {collector.Name}: {agent.State}{process}, {capture}, failures (1h) {collector.ReadFailuresLastHour}{problems}");
        }
    }

    private static string Confirmed(long? confirmed, long now)
    {
        if (confirmed is null) return "-";
        // `now` is taken before the streams are read, so a running collector can confirm after it.
        var seconds = Math.Max(0, now - confirmed.Value) / 1000;
        return seconds switch
        {
            >= 86400 => $"{seconds / 86400}d ago",
            >= 3600 => $"{seconds / 3600}h ago",
            >= 60 => $"{seconds / 60}m ago",
            _ => $"{seconds}s ago",
        };
    }

    internal sealed record Status(string Instance, string Store, string HostIdentity, List<CollectorStatus> Collectors,
        long GeneratedAtUtcMs, string Health, string? Version, string? Channel, string DisplayVersion, DeploymentSource? Source);
    internal sealed record DeploymentSource(string? Branch, string Commit, bool Clean);
    internal sealed record CollectorStatus(string Name, string? Identity, AgentStatus Agent, RunStatus? Run, long ReadFailuresLastHour,
        string Health, List<string> Problems, RunStatus[] RecentRuns, ReadFailure[] RecentReadFailures, CaptureDrift.Counts Drift,
        [property: JsonIgnore] SavedJob Job);
    internal sealed record AgentStatus(string State, int? Pid, JsonValue? LastExitCode);
    internal sealed record RunStatus(long RunId, long StartedAtUtcMs, string? CollectorIdentity, long? ConfirmedUntilUtcMs,
        long? StoppedAtUtcMs, string? StopReason, string? Error,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Stream);
    internal sealed record ReadFailure(long ObservedAtUtcMs, long RunId, string? Scope, string Error, string Stream);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
    [JsonSerializable(typeof(Status))]
    private sealed partial class StatusJson : JsonSerializerContext;
}
