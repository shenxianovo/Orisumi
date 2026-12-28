using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Orisumi.Core;
using Orisumi.Desktop;

namespace Orisumi.Supervisor;

internal static class WindowsSupervisor
{
    internal sealed record Timing(TimeSpan Poll, TimeSpan RestartDelay, TimeSpan StopTimeout)
    {
        internal static Timing Default { get; } = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), RunProcess.ChildStopTimeout);
    }

    internal static void Run(Store store, SupervisorLog log, Timing? timing = null)
    {
        timing ??= Timing.Default;
        var files = new JobFiles(store);
        using var guard = files.Lock();
        Directory.CreateDirectory(files.DirectoryPath);
        using var changed = new AutoResetEvent(false);
        using var ending = new ManualResetEvent(false);
        using var stopped = new ManualResetEvent(false);
        using var window = new SessionWindow("Orisumi Capture", () => { ending.Set(); stopped.WaitOne(); });
        using var group = new CollectorJobObject();
        using var watcher = new FileSystemWatcher(files.DirectoryPath, "*.json");
        watcher.Created += Wake;
        watcher.Changed += Wake;
        watcher.Deleted += Wake;
        watcher.Renamed += Wake;
        watcher.Error += (_, _) => changed.Set();
        watcher.EnableRaisingEvents = true;
        var jobs = new Dictionary<string, Child>();
        var invalid = new Dictionary<string, byte[]?>();
        byte[]? published = null;
        try
        {
            Publish();
            do
            {
                var names = files.Names().ToHashSet();
                foreach (var removed in invalid.Keys.Except(names).ToArray()) invalid.Remove(removed);
                var desired = new Dictionary<string, Child>();
                foreach (var name in names)
                {
                    byte[]? bytes = null;
                    try
                    {
                        bytes = JobFiles.Read(files.Desired(name));
                        if (bytes is null) continue;
                        if (invalid.TryGetValue(name, out var previous) && bytes.AsSpan().SequenceEqual(previous)) continue;
                        desired[name] = jobs.TryGetValue(name, out var current) && bytes.AsSpan().SequenceEqual(current.Configuration)
                            ? current : new Child(name, JobFiles.Parse(bytes), bytes, log, timing);
                        invalid.Remove(name);
                    }
                    catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
                    {
                        if (bytes is not null || !invalid.TryGetValue(name, out var prior) || prior is not null)
                            log.Error($"{name} invalid job: {error.Message}");
                        invalid[name] = bytes;
                    }
                }
                var retiring = jobs.Where(job => desired.GetValueOrDefault(job.Key) != job.Value).ToArray();
                Task.WhenAll(retiring.Select(job => job.Value.Stop())).GetAwaiter().GetResult();
                jobs = desired;
                if (names.Count == 0)
                {
                    log.Info("exiting: no desired jobs");
                    return;
                }
                foreach (var job in retiring.Where(job => desired.ContainsKey(job.Key)))
                    log.Info($"{job.Key} restarting: configuration changed");
                foreach (var child in jobs.Values)
                {
                    if (ending.WaitOne(0)) break;
                    child.Reconcile(group);
                }
                Publish();
            } while (WaitHandle.WaitAny([ending, changed], timing.Poll) != 0);
            // The OS can terminate us as soon as the session window returns.
            log.Info("exiting: session ending");
        }
        finally
        {
            try
            {
                Task.WhenAll(jobs.Values.Select(job => job.Stop())).GetAwaiter().GetResult();
                jobs.Clear();
                Publish();
            }
            finally { stopped.Set(); }
        }

        void Wake(object sender, FileSystemEventArgs e) { if (e.FullPath != files.StatusPath) changed.Set(); }
        void Publish()
        {
            var status = jobs.ToDictionary(pair => pair.Key, pair => pair.Value.Status);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(status, JobJson.Default.DictionaryStringJobStatus);
            if (published is not null && bytes.AsSpan().SequenceEqual(published)) return;
            JobFiles.Write(files.StatusPath, bytes);
            published = bytes;
        }
    }

    private sealed class Child(string name, JobSpec spec, byte[] configuration, SupervisorLog log, Timing timing)
    {
        private Process? process;
        private int? lastExit;
        private long? started;
        private long attempt;
        internal byte[] Configuration => configuration;
        private readonly string hash = JobFiles.Hash(configuration);
        internal JobStatus Status => new(process is null ? "waiting" : "running", process?.Id, lastExit, hash, started);

        internal void Reconcile(CollectorJobObject group)
        {
            if (process is { HasExited: true })
            {
                RecordExit(process);
                process.Dispose();
                process = null;
            }
            if (process is not null || attempt != 0 && Stopwatch.GetElapsedTime(attempt) < timing.RestartDelay) return;
            if (attempt != 0) log.Info($"{name} restarting");
            attempt = Stopwatch.GetTimestamp();
            try
            {
                // Taken before the process can run, so a run it starts is never earlier than this.
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                process = group.Start(spec);
                started = now;
                log.Info($"{name} started pid={process.Id}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException)
            {
                log.Error($"{name} start failed: {error}");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(spec.StandardError)!);
                    File.AppendAllText(spec.StandardError, $"{error.Message}{Environment.NewLine}");
                }
                catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    log.Error($"{name} cannot write error log: {writeError.Message}");
                }
            }
        }

        internal async Task Stop()
        {
            if (process is null) return;
            using (process)
            {
                var exited = process.WaitForExitAsync();
                await RunProcess.StopChild(process, exited, timing.StopTimeout);
                if (!process.HasExited)
                {
                    log.Info($"{name} force-killing pid={process.Id}: stop timeout");
                    process.Kill(entireProcessTree: true);
                }
                await exited;
                RecordExit(process);
            }
            process = null;
        }

        private void RecordExit(Process child)
        {
            lastExit = child.ExitCode;
            log.Info($"{name} exited pid={child.Id} code={lastExit}");
        }
    }
}
