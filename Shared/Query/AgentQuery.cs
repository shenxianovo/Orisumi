using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

// Session identifies the actual thread, Root the conversation to which it belongs.
public sealed record AgentSession(string Root, string Session, string? Title, string? Cwd, string? Branch);
public sealed record AgentTool(string Root, string Session, string Tool, string Input, long? End = null,
    long? ExitCode = null, string? Server = null, int? Index = null);
public sealed record AgentTurn(string Session, string? Key);
public sealed record AgentActivity(string? Device, string Source, IEnumerable<Event<AgentSession>> Activity,
    IEnumerable<Event<AgentTool>> Tools, IEnumerable<Interval<AgentTurn>> Turns);

public static class AgentQuery
{
    internal static readonly string[] Sources = ["claude", "codex", "antigravity", SourceTables.ChatGpt];

    internal static readonly string[] LocalSources = [.. Sources.Where(s => !SourceTables.IsShared(s))];

    internal static IEnumerable<(string Source, FactStream[] Streams)> SharedGroups(IReadOnlyList<FactDevice> devices)
    {
        foreach (var source in Sources.Where(SourceTables.IsShared))
            if (FactDevice.Streams(devices, source) is { Length: > 0 } streams)
                yield return (source, streams);
    }

    internal static IEnumerable<(FactDevice? Device, string Source, IReadOnlyList<FactStream> Streams)> Groups(
        IReadOnlyList<FactDevice> devices)
    {
        foreach (var device in devices)
        foreach (var (source, streams) in device.Sources)
            if (LocalSources.Contains(source)) yield return (device, source, streams);
        foreach (var (source, streams) in SharedGroups(devices))
            yield return (null, source, streams);
    }

    public static IEnumerable<AgentActivity> Read(Store store, QueryRange range)
    {
        if (range.From >= range.To) yield break;
        foreach (var (device, source, streams) in Groups(FactDevice.Read(store, Sources).ToArray()))
        {
            var metadata = new AgentMetadata();
            metadata.Read(source, [.. streams.Select(s => s.Paths)]);
            yield return new(device?.Key, source, Activity(source, streams, metadata, range),
                AgentTools.Read(source, streams, metadata, range), AgentTurns.Read(source, streams, range, metadata));
        }
    }

    // Local activity includes revisions. ChatGPT contributes each visible message on the active path once.
    internal static IEnumerable<Event<AgentSession>> Activity(string source, IReadOnlyList<FactStream> streams,
        AgentMetadata metadata, QueryRange range)
    {
        if (source == SourceTables.ChatGpt)
        {
            foreach (var message in ChatGptMessages.Read(streams, range, true, null, null, includeText: false))
                yield return new(message.At, new(message.Session, message.Session, metadata.Get(message.Session).Title, null, null),
                    message.Stamp);
            yield break;
        }
        var roots = new Dictionary<string, string>();
        foreach (var stream in streams)
        {
            Event<AgentSession> Item(string id, long at, long observed, long seq, string? branch = null)
            {
                if (!roots.TryGetValue(id, out var root)) roots.Add(id, root = metadata.Root(id));
                var info = metadata.Get(root);
                return new(at, new(root, id, info.Title, info.Cwd, branch ?? info.Branch), new(observed, new(source, stream.Id, seq)));
            }

            if (source == "antigravity")
            {
                foreach (var step in AgentEvents.AntigravitySteps(stream.Paths, range.To, includeContent: false))
                    if (range.Contains(step.ActivityAt))
                        yield return Item(step.Conversation, step.ActivityAt, step.Observed, step.Seq);
                continue;
            }
            var sql = source switch
            {
                "claude" => """
                    SELECT session,created_at,at,seq,git_branch
                    FROM event WHERE created_at >= $from AND created_at < $to ORDER BY created_at,seq
                    """,
                "codex" => """
                    SELECT thread,coalesce(completed_at,recorded_at,started_at) AS activity,at,seq
                    FROM item WHERE activity >= $from AND activity < $to ORDER BY activity,seq
                    """,
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            var paths = SegmentFolder.SelectSegments(stream.Paths, range.From, range.To);
            foreach (var r in SegmentRows.Read(paths, sql, range.From, range.To))
            {
                yield return Item(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3),
                    source == "claude" ? r.Text(4) : null);
            }
        }
    }
}
