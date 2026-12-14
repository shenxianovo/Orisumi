using Orisumi.Capture.Segments;

namespace Orisumi.Cli.Day;

internal sealed record DaySession(string Source, string Id, string? Title, string? Cwd, string? Branch,
    long Start, long End, long Prompts, int Subagents, FactRef First, FactRef Last);

internal static class DayAgents
{
    private sealed record Event(long At, long Observed, FactRef Ref);

    private sealed class Session
    {
        internal Event? First, Last;
        internal long Prompts;
        internal HashSet<string> Children { get; } = [];
        internal HashSet<string> PromptIds { get; } = [];
        internal AgentMetadata Claude { get; } = new();

        internal void Include(Event item)
        {
            if (First == null || item.At < First.At || item.At == First.At && Prefer(item, First, true)) First = item;
            if (Last == null || item.At > Last.At || item.At == Last.At && Prefer(item, Last, false)) Last = item;
        }

        private static bool Prefer(Event item, Event prior, bool first)
        {
            if (item.Ref.Stream == prior.Ref.Stream)
                return first ? item.Ref.Seq < prior.Ref.Seq : item.Ref.Seq > prior.Ref.Seq;
            return item.Observed < prior.Observed || item.Observed == prior.Observed &&
                string.CompareOrdinal(item.Ref.Stream, prior.Ref.Stream) < 0;
        }
    }

    internal static void Read(string source, IReadOnlyList<FactStream> streams, DeviceDays days)
    {
        var events = days.Events;
        var emit = events == null || events.Emits(source) && (events.Wants("message") || events.Wants("session"));
        if (!emit && !days.NeedsIdleFacts) return;
        var range = days.Range;
        var metadata = new AgentMetadata();
        metadata.Read(source, streams.Select(s => s.Paths));
        if (days.NeedsIdleFacts) DayTurns.Read(source, streams, days, metadata);
        if (!emit) return;
        if (events != null)
        {
            if (events.Wants("message"))
                foreach (var line in SaidMessages.Lines(days.Facts, source, streams, metadata, range, replies: true, agents: false))
                {
                    var m = line.Message;
                    events.Add(source, "message", m.At, m.Text, new(m.Observed, m.Ref), new()
                    {
                        ["role"] = m.Reply ? "assistant" : "user", ["session"] = line.Root, ["title"] = line.Info.Title,
                        ["cwd"] = line.Info.Cwd, ["via"] = line.Via
                    }, fullText: m.Text);
                }
            if (!events.Wants("session")) return;
        }
        var sessions = new Dictionary<(DayDevice Device, string Root), Session>();
        var roots = new Dictionary<string, string>();
        foreach (var stream in streams)
        {
            if (source == "antigravity")
            {
                var inputs = new Dictionary<(string Conversation, long Index), AgentEvents.Step>();
                foreach (var step in AgentEvents.AntigravitySteps(stream.Paths, range.To, includeContent: false))
                {
                    if (range.Contains(step.ActivityAt))
                        Include(step.Conversation, step.ActivityAt, step.Observed, step.Seq, null);
                    if (step.Type == "USER_INPUT") inputs[(step.Conversation, step.Index)] = step;
                    else inputs.Remove((step.Conversation, step.Index));
                }
                // A later revision can add created_at and move the prompt to an earlier day: count each prompt
                // once, on the day of its last revision, as said does.
                foreach (var step in inputs.Values)
                    if (range.Contains(step.At))
                        Include(step.Conversation, step.At, step.FirstObserved, step.FirstSeq, step.Index.ToString());
                continue;
            }
            var sql = source switch
            {
                "claude" => $"""
                    SELECT session,created_at,{AgentEvents.ClaudePromptSql},cwd,git_branch,uuid,NULL,NULL,at,seq
                    FROM event WHERE created_at >= $from AND created_at < $to ORDER BY created_at,seq
                    """,
                "codex" => """
                    SELECT thread,coalesce(completed_at,recorded_at,started_at) AS activity,item_type='UserMessage',NULL,NULL,item_id,src,turn_id,at,seq
                    FROM item WHERE activity >= $from AND activity < $to ORDER BY activity,seq
                    """,
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            var paths = SegmentFolder.SelectSegments(stream.Paths, range.From, range.To);
            foreach (var r in SegmentRows.Read(paths, sql, range.From, range.To))
            {
                var id = r.GetString(0);
                var at = r.GetInt64(1);
                var prompt = r.Number(2) != 1 ? null : source == "claude" ? r.Text(5) ?? "" :
                    AgentEvents.CodexKey(r.Text(5), r.Text(6), r.Text(7), at);
                var session = Include(id, at, r.GetInt64(8), r.GetInt64(9), prompt);
                if (source == "claude") session.Claude.ObserveClaude(id, at, r.Text(3), r.Text(4));
            }

            Session Include(string id, long at, long observed, long seq, string? prompt)
            {
                if (!roots.TryGetValue(id, out var root)) roots.Add(id, root = metadata.Root(id));
                var key = (days.At(at), root);
                if (!sessions.TryGetValue(key, out var session)) sessions.Add(key, session = new());
                session.Include(new(at, observed, new(source, stream.Id, seq)));
                if (root != id) session.Children.Add(id);
                else if (prompt != null && (prompt == "" || session.PromptIds.Add(prompt))) session.Prompts++;
                return session;
            }
        }

        foreach (var ((device, root), session) in sessions)
        {
            var info = metadata.Get(root);
            var location = source == "claude" ? session.Claude.Get(root) : info;
            var first = session.First!;
            var last = session.Last!;
            if (events == null)
                device.Sessions.Add(new(source, root, info.Title, location.Cwd, location.Branch,
                    first.At, last.At, session.Prompts, session.Children.Count, first.Ref, last.Ref));
            else
                events.Add(source, "session", first.At, info.Title ?? location.Cwd, new(first.Observed, first.Ref), new()
                {
                    ["id"] = root, ["title"] = info.Title, ["cwd"] = location.Cwd, ["git_branch"] = location.Branch,
                    ["prompts"] = session.Prompts, ["subagents"] = session.Children.Count, ["last_ref"] = last.Ref.ToString()
                }, last.At);
        }
    }
}
