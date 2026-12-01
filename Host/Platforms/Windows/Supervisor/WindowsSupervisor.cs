using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Orisumi.Core;
using Orisumi.Desktop;

namespace Orisumi.Supervisor;

internal static class WindowsSupervisor
{
    internal static int Run(string root)
    {
        var store = Instance.Open(root).Store;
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
        byte[]? published = null;
        try
        {
            Publish();
            do
            {
                var desired = files.Names().Select(name => (Name: name, Bytes: JobFiles.Read(files.Desired(name))))
                    .Where(item => item.Bytes is not null).ToDictionary(item => item.Name, item => item.Bytes!);
                var retiring = jobs.Where(job => !desired.TryGetValue(job.Key, out var bytes) ||
                    !bytes.AsSpan().SequenceEqual(job.Value.Configuration)).ToArray();
                Task.WhenAll(retiring.Select(job => job.Value.Stop())).GetAwaiter().GetResult();
                foreach (var job in retiring) jobs.Remove(job.Key);
                if (desired.Count == 0) return 0;
                foreach (var (name, bytes) in desired)
                {
                    if (ending.WaitOne(0)) break;
                    if (!jobs.TryGetValue(name, out var child))
                    {
                        var spec = JsonSerializer.Deserialize(bytes, JobJson.Default.JobSpec)
                            ?? throw new InvalidDataException($"无效的任务：{name}");
                        jobs.Add(name, child = new(spec, bytes));
                    }
                    child.Reconcile(group);
                }
                Publish();
            } while (WaitHandle.WaitAny([ending, changed], TimeSpan.FromSeconds(2)) != 0);
            return 0;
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

    private sealed class Child(JobSpec spec, byte[] configuration)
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
                lastExit = process.ExitCode;
                process.Dispose();
                process = null;
            }
            if (process is not null || attempt != 0 && Stopwatch.GetElapsedTime(attempt) < TimeSpan.FromSeconds(10)) return;
            attempt = Stopwatch.GetTimestamp();
            try
            {
                // Taken before the process can run, so a run it starts is never earlier than this.
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                process = group.Start(spec);
                started = now;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(spec.StandardError)!);
                File.AppendAllText(spec.StandardError, $"{error.Message}{Environment.NewLine}");
            }
        }

        internal async Task Stop()
        {
            if (process is null) return;
            using (process)
            {
                var exited = process.WaitForExitAsync();
                await RunProcess.StopChild(process, exited);
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await exited;
            }
            process = null;
        }
    }
}
