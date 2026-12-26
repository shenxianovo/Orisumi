using System.Text.Json.Nodes;

namespace Orisumi.Desktop;

internal sealed record JobSpec(string[] Command, string WorkingDirectory, string StandardOutput, string StandardError, string? Identity = null);

// LastExitCode is the previous process's exit, kept while a restarted one runs; StartedAtUtcMs is when the running one started.
internal record SavedJob(string Source, bool Registered, bool Supervised, string State, int? Pid, JsonValue? LastExitCode,
    long? StartedAtUtcMs = null);

// Inspect includes the requested sources, installed collectors and registrations belonging to this instance.
internal interface ICollectorJobs
{
    Task<IReadOnlyDictionary<string, SavedJob>> Inspect(IEnumerable<string> sources, CancellationToken token);
    Task<IReadOnlyDictionary<string, SavedJob>> Status(IEnumerable<string> sources, CancellationToken token) => Inspect(sources, token);
    Task<string> Set(string source, JobSpec? desired, CancellationToken token);
    Task<string> StartStopped(string source, JobSpec spec, CancellationToken token) => Set(source, spec, token);
    // Fails unless every job started by Set or Restore keeps running. Windows already waits for that in both.
    Task WaitUntilRunning(IEnumerable<string> sources, CancellationToken token) => Task.CompletedTask;
    Task StopSources(string[] sources, CancellationToken token) =>
        Task.WhenAll(sources.Select(source => Set(source, null, token)));
    Task Restore(SavedJob previous, CancellationToken token);
    // Registers a job again after the host it starts from was replaced.
    Task MoveToHost(SavedJob job, CancellationToken token) => Restore(job, token);
}

internal static class CollectorJobs
{
    internal static async Task StopAll(this ICollectorJobs jobs, CancellationToken token, IEnumerable<string>? sources = null)
    {
        var known = await jobs.Status(sources ?? [], token);
        await jobs.StopSources(known.Values.Where(job => job.Supervised || job.Registered).Select(job => job.Source).ToArray(), token);
    }
}
