using Orisumi.Core;
using System.Text.Json.Nodes;

namespace Orisumi.Desktop;

internal sealed record JobSpec(string[] Command, string WorkingDirectory, string StandardOutput, string StandardError, string Identity)
{
    internal static JobSpec For(Store store, string source, string identity, string? managedHost = null)
    {
        string[] host = managedHost is null ? [store.HostExecutable] : [RunProcess.Dotnet, managedHost];
        return new([.. host, "--store", store.Root, source, "capture"], store.Root,
            Path.Combine(store.Logs, source + ".out.log"), Path.Combine(store.Logs, source + ".err.log"), identity);
    }
}

// LastExitCode is the previous process's exit, kept while a restarted one runs; StartedAtUtcMs is when the running one started.
internal record SavedJob(string Source, bool Registered, bool Supervised, string State, int? Pid, JsonValue? LastExitCode,
    long? StartedAtUtcMs = null);

// Inspect includes the requested sources, built-in collectors and registrations belonging to this instance.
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
}

/// Only Windows needs one, to register the task. The window and the tray see this as its own exit code, and run the same command again as administrator.
internal sealed class NeedsAdministratorException(string message, Exception inner) : UnauthorizedAccessException(message, inner)
{
    internal const int ExitCode = 5;
}

internal static class CollectorJobs
{
    internal static async Task StopAll(this ICollectorJobs jobs, CancellationToken token, IEnumerable<string>? sources = null)
    {
        var known = await jobs.Status(sources ?? [], token);
        await jobs.StopSources(known.Values.Where(job => job.Supervised || job.Registered).Select(job => job.Source).ToArray(), token);
    }
}
