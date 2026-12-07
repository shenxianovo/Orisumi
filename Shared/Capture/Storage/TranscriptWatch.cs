using System.Threading.Channels;

namespace Orisumi.Capture.Storage;

public static class TranscriptWatch
{
    public static async Task Run(string source, CancellationToken cancellation, TimeSpan reconcileInterval,
        Func<string, bool> isSource, Func<string, bool> isTranscript, Func<string, bool> isDatabase,
        Func<bool, IReadOnlyCollection<string>?, string> capture)
    {
        var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        FileSystemWatcher? watcher = null;
        FileSystemWatcher? parentWatcher = null;
        var interrupted = 0;
        var gate = new Lock();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var scan = false;

        void Changed(object sender, FileSystemEventArgs change)
        {
            if (!isSource(change.FullPath)) return;
            lock (gate)
            {
                if (change.ChangeType == WatcherChangeTypes.Changed && isTranscript(change.FullPath)) paths.Add(change.FullPath);
                else if (!isDatabase(change.FullPath)) scan = true;
            }
            changes.Writer.TryWrite(true);
        }
        void Interrupt()
        {
            Interlocked.Exchange(ref interrupted, 1);
            changes.Writer.TryWrite(true);
        }
        void BindParent()
        {
            parentWatcher?.Dispose();
            parentWatcher = null;
            // When several ancestors are missing, follow their creation down to the source.
            var child = source;
            var parent = Path.GetDirectoryName(child);
            while (parent != null && !Directory.Exists(parent))
            {
                child = parent;
                parent = Path.GetDirectoryName(child);
            }
            if (parent == null) return;
            FileSystemWatcher? candidate = null;
            try
            {
                candidate = new FileSystemWatcher(parent, Path.GetFileName(child)) { NotifyFilter = NotifyFilters.DirectoryName };
                candidate.Created += (_, _) => Interrupt();
                candidate.Deleted += (_, _) => Interrupt();
                candidate.Renamed += (_, _) => Interrupt();
                candidate.Error += (_, _) => Interrupt();
                candidate.EnableRaisingEvents = true;
                parentWatcher = candidate;
                candidate = null;
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
            {
                candidate?.Dispose();
                Interlocked.Exchange(ref interrupted, 1);
            }
        }
        void BindSource()
        {
            watcher?.Dispose();
            watcher = null;
            if (!Directory.Exists(source)) return;
            FileSystemWatcher? candidate = null;
            try
            {
                candidate = new FileSystemWatcher(source)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                };
                candidate.Changed += Changed; candidate.Created += Changed; candidate.Deleted += Changed;
                candidate.Renamed += (_, change) =>
                {
                    if (!isSource(change.OldFullPath) && !isSource(change.FullPath)) return;
                    lock (gate) scan = true;
                    changes.Writer.TryWrite(true);
                };
                candidate.Error += (_, _) => Interrupt();
                candidate.EnableRaisingEvents = true;
                watcher = candidate;
                candidate = null;
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
            {
                candidate?.Dispose();
                Interlocked.Exchange(ref interrupted, 1);
            }
        }
        var clock = TimeProvider.System;
        var lastReconciled = clock.GetTimestamp();
        var reconcile = true;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var failed = false;
                var started = clock.GetTimestamp();
                try
                {
                    if (Interlocked.Exchange(ref interrupted, 0) != 0 || watcher is null || parentWatcher is null || !Directory.Exists(source))
                    {
                        reconcile = true;
                        BindParent();
                        BindSource();
                    }
                    reconcile |= clock.GetElapsedTime(lastReconciled, started) >= reconcileInterval;
                    string[]? changed;
                    lock (gate)
                    {
                        changed = reconcile || scan ? null : paths.ToArray();
                        paths.Clear();
                        scan = false;
                    }
                    Console.WriteLine(capture(reconcile, changed));
                    if (reconcile) lastReconciled = started;
                    reconcile = false;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                    System.Text.DecoderFallbackException or Microsoft.Data.Sqlite.SqliteException)
                {
                    failed = true;
                    lock (gate) scan = true;
                    Console.Error.WriteLine($"Capture failed for {source}: {error.Message}");
                }
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                // Notifications do not move the deadline for full prefix reconciliation.
                var wait = failed ? TimeSpan.FromSeconds(5) : reconcileInterval - clock.GetElapsedTime(lastReconciled);
                if (wait <= TimeSpan.Zero) continue;
                wake.CancelAfter(wait);
                try
                {
                    await changes.Reader.ReadAsync(wake.Token);
                    await Task.Delay(150, cancellation);
                    while (changes.Reader.TryRead(out _)) { }
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally { watcher?.Dispose(); parentWatcher?.Dispose(); }
    }
}
