using Orisumi.Capture.Segments;

namespace Orisumi.Cli.Day;

internal sealed record DaySession(string Source, string Id, string? Title, string? Cwd, string? Branch,
    long Start, long End, long Prompts, int Subagents);

internal sealed class DayAgents
{
    private sealed class Session
    {
        internal long Start = long.MaxValue, End = long.MinValue, Prompts;
    }

    private readonly Dictionary<(string Source, string Id), Session> sessions = [];
    private readonly HashSet<(string Session, string Uuid)> claudePrompts = [];
    private readonly HashSet<(string Thread, string Key)> codexPrompts = [];
    private readonly HashSet<(string Conversation, long Step)> inputSteps = [];

    internal void ReadEvents(string source, IReadOnlyList<string> paths, DayRange day)
    {
        if (source == "antigravity")
        {
            ReadAntigravitySteps(paths, day);
            return;
        }
        var sql = source switch
        {
            "claude" => $"""
                SELECT session,created_at,{AgentEvents.ClaudePromptSql},cwd,git_branch,uuid,NULL,NULL
                FROM event WHERE created_at >= $from AND created_at < $to ORDER BY created_at,seq
                """,
            "codex" => """
                SELECT thread,coalesce(completed_at,recorded_at,started_at) AS activity,item_type='UserMessage',NULL,NULL,item_id,src,turn_id
                FROM item WHERE activity >= $from AND activity < $to ORDER BY activity,seq
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        foreach (var r in SegmentRows.Read(paths, sql, day.From, day.To))
        {
            var id = r.GetString(0);
            var at = r.GetInt64(1);
            var prompt = r.Number(2) == 1;
            if (prompt)
            {
                if (source == "claude")
                {
                    if (r.Text(5) is { Length: > 0 } uuid) prompt = claudePrompts.Add((id, uuid));
                }
                else
                {
                    var key = AgentEvents.CodexKey(r.Text(5), r.Text(6), r.Text(7), at);
                    prompt = codexPrompts.Add((id, key));
                }
            }
            var session = Get(source, id);
            session.Start = Math.Min(session.Start, at);
            session.End = Math.Max(session.End, at);
            if (prompt) session.Prompts++;
            if (source == "claude") Metadata(source).ObserveClaude(id, at, r.Text(3), r.Text(4));
        }
    }

    // Reconstruct Antigravity steps across segments so a later sparse revision omitting created_at
    // keeps its original prompt timestamp and never double-counts prompts across days or months.
    private void ReadAntigravitySteps(IReadOnlyList<string> paths, DayRange day)
    {
        foreach (var step in AgentEvents.AntigravitySteps(paths, day.To, includeContent: false))
        {
            var activityAt = step.ActivityAt;
            if (activityAt >= day.From && activityAt < day.To)
            {
                var session = Get("antigravity", step.Conversation);
                session.Start = Math.Min(session.Start, activityAt);
                session.End = Math.Max(session.End, activityAt);
            }
            var promptAt = step.Created ?? step.Observed;
            if (step.Type == "USER_INPUT" && promptAt >= day.From && promptAt < day.To && inputSteps.Add((step.Conversation, step.Index)))
            {
                var session = Get("antigravity", step.Conversation);
                session.Start = Math.Min(session.Start, promptAt);
                session.End = Math.Max(session.End, promptAt);
                session.Prompts++;
            }
        }
    }

    internal IEnumerable<DaySession> Fold()
    {
        var roots = new Dictionary<(string Source, string Id), (long Start, long End, int Children)>();
        foreach (var (key, session) in sessions)
        {
            if (session.Start == long.MaxValue) continue;
            var root = (key.Source, Id: Metadata(key.Source).Root(key.Id));
            var child = root != key ? 1 : 0;
            roots[root] = roots.TryGetValue(root, out var span)
                ? (Math.Min(span.Start, session.Start), Math.Max(span.End, session.End), span.Children + child)
                : (session.Start, session.End, child);
        }

        foreach (var (key, span) in roots)
        {
            var session = sessions.GetValueOrDefault(key);
            var info = Metadata(key.Source).Get(key.Id);
            yield return new(key.Source, key.Id, info.Title, info.Cwd, info.Branch,
                span.Start, span.End, session?.Prompts ?? 0, span.Children);
        }
    }

    internal void ReadMetadata(string source, IEnumerable<string[]> groups)
    {
        if (sessions.Keys.Any(k => k.Source == source)) Metadata(source).Read(source, groups);
    }

    private readonly Dictionary<string, AgentMetadata> metadata = [];

    private AgentMetadata Metadata(string source)
    {
        if (!metadata.TryGetValue(source, out var value)) metadata.Add(source, value = new());
        return value;
    }

    private Session Get(string source, string id)
    {
        if (!sessions.TryGetValue((source, id), out var session))
            sessions.Add((source, id), session = new());
        return session;
    }
}
