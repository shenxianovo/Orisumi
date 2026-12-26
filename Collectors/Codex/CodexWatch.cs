using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Collectors.Codex;

public static partial class CodexCollector
{
    public static Task Watch(string store, CancellationToken cancellation) =>
        Watch(store, cancellation, TimeSpan.FromSeconds(60));

    internal static async Task Watch(string store, CancellationToken cancellation, TimeSpan reconcileInterval)
    {
        var source = SourceHome();
        using var writer = new SegmentStreamWriter(store, CodexSchema.Schema, Collector.Identity);
        using var chat = new ChatGptReader(store, source);
        bool IsDatabase(string path) => Path.GetRelativePath(source, path) is "state_5.sqlite" or "state_5.sqlite-wal" or "state_5.sqlite-journal";
        bool IsSource(string path)
        {
            var relative = Path.GetRelativePath(source, path);
            return IsDatabase(path) || RolloutDirectories.Any(directory => relative == directory ||
                relative.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        }
        try
        {
            await TranscriptWatch.Run(source, cancellation, reconcileInterval, IsSource, IsRollout, IsDatabase,
                (reconcile, paths) =>
                {
                    try { return Capture(writer, source, reconcile, cancellation, paths); }
                    finally { if (reconcile && !cancellation.IsCancellationRequested) chat.Capture(cancellation); }
                });
        }
        catch (Exception error) { writer.Stop(error); throw; }
    }
}
