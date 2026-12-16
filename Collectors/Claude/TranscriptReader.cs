using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Collectors.Claude;

// Tracks Claude's project files and their source IDs across moves and replacements.
internal sealed class TranscriptReader(SegmentRound round, CancellationToken stop)
{
    internal long BytesRead { get; private set; }
    internal long RecordsRead { get; private set; }
    internal delegate void Observe(string path, string sourceId, int lineNumber, JsonElement row, byte[] utf8, DriftProbe drift, Func<bool> acceptLine);

    internal void Read(string projects, IReadOnlyCollection<string>? changedPaths, Observe observe)
    {
        var cursors = round.GetProgressByPrefix("cursor:").Select(pair =>
            JsonSerializer.Deserialize(pair.Value, ClaudeJson.Default.TranscriptCursor)!).ToArray();
        var byIdentity = cursors.ToDictionary(cursor => cursor.File.Identity, StringComparer.Ordinal);
        var byPath = cursors.ToLookup(cursor => cursor.File.Path, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // File order is deterministic; it does not claim a cross-file event order.
        if (changedPaths?.Any(path => !File.Exists(path)) == true) changedPaths = null;
        var files = (changedPaths ?? Directory.EnumerateDirectories(projects)
            .SelectMany(ProjectLogs).ToArray())
            .Order(StringComparer.Ordinal)
            .Select(path =>
            {
                using var reader = new JsonlReader(path, stop: stop);
                return (Path: path, reader.Identity, reader.Length, reader.Modified);
            }).DistinctBy(file => file.Identity).ToArray();
        // A path replacement may also be a rotation; inspect all paths before reusing its stream identity.
        if (changedPaths is not null && files.Any(file => !byIdentity.ContainsKey(file.Identity)))
        {
            Read(projects, null, observe);
            return;
        }
        var identities = files.Select(file => file.Identity).ToHashSet(StringComparer.Ordinal);
        foreach (var file in files)
        {
            stop.ThrowIfCancellationRequested();
            var path = file.Path;
            var identity = file.Identity;
            var previous = byIdentity.GetValueOrDefault(identity)
                ?? byPath[path].FirstOrDefault(cursor => !identities.Contains(cursor.File.Identity));
            var sourceId = previous?.SourceId ?? Guid.NewGuid().ToString("N");
            if (!seen.Add(sourceId)) continue;
            if (previous is { Present: true } && previous.File is var saved && saved.Identity == identity &&
                saved.Path == path && saved.Length == file.Length && saved.Modified == file.Modified) continue;
            using var reader = new JsonlReader(path, stop: stop);
            if (reader.Identity != identity) throw new IOException($"Claude transcript was replaced during enumeration: {path}");
            var plan = reader.Plan(previous?.File);
            var reason = SourceFileState.Reason(plan, previous?.File, previous?.Present == true, path);
            if (plan.Change == JsonlChange.Unchanged && reason is null) continue;
            JsonlCursor cursor;
            if (plan.Change == JsonlChange.Unchanged)
            {
                cursor = previous!.File with { Path = path };
            }
            else
            {
                var dedup = new FileDeduplication(round, sourceId, plan.Resets);
                var read = reader.Read(plan, (number, line) =>
                {
                    if (string.IsNullOrWhiteSpace(line)) return;
                    try
                    {
                        var utf8 = Encoding.UTF8.GetBytes(line);
                        var drift = new DriftProbe(round, $"{sourceId}:{number}", scope: "project_logs");
                        using var document = drift.ParseRecord(utf8);
                        if (document.RootElement.ValueKind != JsonValueKind.Object)
                            throw new InvalidDataException($"Claude transcript record is not an object: {path}:{number}");
                        RecordsRead++;
                        observe(path, sourceId, number, document.RootElement, utf8, drift, () => dedup.Observe(utf8));
                    }
                    catch (JsonException error) { throw new InvalidDataException($"Invalid Claude transcript JSON: {path}:{number}", error); }
                });
                dedup.Save(round);
                cursor = read.Cursor;
                BytesRead += read.BytesRead;
            }
            if (reason is not null) SourceFileState.Write(round, sourceId, path, reason, identity, previous?.File.Offset, cursor.Length);
            Save(new(sourceId, cursor, true));
        }
        foreach (var missing in cursors.Where(cursor => changedPaths is null && cursor.Present && !seen.Contains(cursor.SourceId)))
        {
            SourceFileState.Write(round, missing.SourceId, missing.File.Path, "missing", missing.File.Identity, missing.File.Offset, null);
            Save(missing with { Present = false });
        }
    }

    private static IEnumerable<string> ProjectLogs(string project) =>
        Directory.EnumerateFiles(project, "*.jsonl").Concat(Directory.EnumerateDirectories(project)
            .Select(session => Path.Combine(session, "subagents"))
            .Where(Directory.Exists)
            .SelectMany(subagents => Directory.EnumerateFiles(subagents, "*.jsonl")));

    internal static bool IsTranscript(string projects, string path)
    {
        if (!path.EndsWith(".jsonl", StringComparison.Ordinal)) return false;
        var parts = Path.GetRelativePath(projects, path).Split(Path.DirectorySeparatorChar);
        return parts.Length == 2 || parts is [_, _, "subagents", _];
    }

    internal static (string? SessionId, string? AgentId) AgentSource(string projects, string path)
    {
        var parts = Path.GetRelativePath(projects, path).Split(Path.DirectorySeparatorChar);
        if (parts is not [_, var sessionId, "subagents", var name]) return default;
        var id = Path.GetFileNameWithoutExtension(name);
        return (sessionId, id.StartsWith("agent-", StringComparison.Ordinal) ? id["agent-".Length..] : id);
    }

    private void Save(TranscriptCursor cursor) => round.SetProgress("cursor:" + cursor.SourceId,
        JsonSerializer.Serialize(cursor, ClaudeJson.Default.TranscriptCursor));
}

internal sealed record TranscriptCursor(string SourceId, JsonlCursor File, bool Present);

[JsonSerializable(typeof(TranscriptCursor))]
[JsonSerializable(typeof(HashSet<string>))]
[JsonSerializable(typeof(Dictionary<string, UsageProgress>))]
internal partial class ClaudeJson : JsonSerializerContext;
