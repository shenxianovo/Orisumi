using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Collectors.Claude;

public static partial class ClaudeCollector
{
    // One capture round, for tests; the resident Watch holds the writer for its lifetime.
    public static string Capture(string store)
    {
        using var writer = new SegmentStreamWriter(store, ClaudeSchema.Schema, Collector.Identity);
        return Capture(writer, null);
    }

    internal static string Capture(SegmentStreamWriter writer, IReadOnlyCollection<string>? changedPaths,
        CancellationToken stop = default) =>
        writer.Run(round =>
        {
            var projects = Projects();
            if (!Directory.Exists(projects)) throw new DirectoryNotFoundException($"Claude Code projects directory not found: {projects}");
            var written = Import(round, projects, changedPaths, stop, out var bytes, out var records);
            return $"Claude Code: {written} source records captured in {writer.CurrentPath}, " +
                $"{records} records parsed, {bytes} transcript bytes read";
        }, failureScope: "project_logs");

    public static async Task Watch(string store, CancellationToken cancellation)
    {
        var projects = Projects();
        var home = Path.GetDirectoryName(projects)!;
        using var writer = new SegmentStreamWriter(store, ClaudeSchema.Schema, Collector.Identity);
        bool IsTranscript(string path) =>
            path.StartsWith(projects + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            TranscriptReader.IsTranscript(projects, path);
        bool IsSource(string path)
        {
            if (path == projects) return true;
            if (!path.StartsWith(projects + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
            if (TranscriptReader.IsTranscript(projects, path)) return true;
            var parts = Path.GetRelativePath(projects, path).Split(Path.DirectorySeparatorChar);
            return (parts.Length <= 2 || parts is [_, _, "subagents"]) && !File.Exists(path);
        }
        try
        {
            await TranscriptWatch.Run(home, cancellation, TimeSpan.FromMinutes(5), IsSource, IsTranscript, _ => false,
                (_, changed) => Capture(writer, changed, cancellation));
        }
        catch (Exception error) { writer.Stop(error); throw; }
    }

    private static string Projects()
    {
        var home = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        return Path.GetFullPath(Path.Combine(string.IsNullOrWhiteSpace(home)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude") : home, "projects"));
    }
}
