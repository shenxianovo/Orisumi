using Orisumi.Capture.Segments;

namespace Orisumi.Query.Day;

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
        var emitSessions = events == null || events.Emits(source) && events.Wants("session");
        var emitMessages = events != null && events.Emits(source) && events.Wants("message");
        var emitTools = events != null && events.Emits(source) && events.Wants("tool");
        var windows = days.AttentionTitles != null;
        if (!emitSessions && !emitMessages && !emitTools && !days.NeedsIdleFacts && !windows) return;
        var range = days.Range;
        var metadata = new AgentMetadata();
        metadata.Read(source, [.. streams.Select(s => s.Paths)], folders: emitSessions || emitMessages);
        if (emitTools) AgentTools.Read(source, streams, metadata, range, events!);
        if (windows) days.AgentWindows.Add(source, metadata);
        if (days.NeedsIdleFacts) DayTurns.Read(source, streams, days, metadata);
        if (!emitSessions && !emitMessages) return;

        var sessions = new Dictionary<(DayDevice Device, string Root), Session>();
        Session Include(string root, Event item)
        {
            var key = (days.At(item.At), root);
            if (!sessions.TryGetValue(key, out var session)) sessions.Add(key, session = new());
            session.Include(item);
            return session;
        }

        foreach (var line in SaidMessages.Lines(days.Facts, source, streams, metadata, range, replies: emitMessages, agents: false))
        {
            var m = line.Message;
            if (emitSessions && !m.Reply) Include(line.Root, new(m.At, m.Observed, m.Ref)).Prompts++;
            if (emitMessages)
                events!.Add(source, "message", m.At, m.Text, new(m.Observed, m.Ref), new()
                {
                    ["role"] = m.Reply ? "assistant" : "user", ["session"] = line.Root, ["title"] = line.Info.Title,
                    ["cwd"] = line.Info.Cwd, ["via"] = line.Via
                }, fullText: m.Text);
        }
        if (!emitSessions) return;

        // Session activity includes non-message events and child sessions, even when there are no prompts.
        var roots = new Dictionary<string, string>();
        foreach (var stream in streams)
        {
            Session Activity(string id, long at, long observed, long seq)
            {
                if (!roots.TryGetValue(id, out var root)) roots.Add(id, root = metadata.Root(id));
                var session = Include(root, new(at, observed, new(source, stream.Id, seq)));
                if (root != id) session.Children.Add(id);
                return session;
            }

            if (source == "antigravity")
            {
                foreach (var step in AgentEvents.AntigravitySteps(stream.Paths, range.To, includeContent: false))
                    if (range.Contains(step.ActivityAt)) Activity(step.Conversation, step.ActivityAt, step.Observed, step.Seq);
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
                var id = r.GetString(0);
                var at = r.GetInt64(1);
                var session = Activity(id, at, r.GetInt64(2), r.GetInt64(3));
                if (source == "claude") session.Claude.ObserveBranch(id, at, r.Text(4));
            }
        }

        foreach (var ((device, root), session) in sessions)
        {
            var info = metadata.Get(root);
            var branch = (source == "claude" ? session.Claude.Get(root) : info).Branch;
            var first = session.First!;
            var last = session.Last!;
            if (events == null)
                device.Sessions.Add(new(source, root, info.Title, info.Cwd, branch,
                    first.At, last.At, session.Prompts, session.Children.Count, first.Ref, last.Ref));
            else
                events.Add(source, "session", first.At, info.Title ?? info.Cwd, new(first.Observed, first.Ref), new()
                {
                    ["id"] = root, ["title"] = info.Title, ["cwd"] = info.Cwd, ["git_branch"] = branch,
                    ["prompts"] = session.Prompts, ["subagents"] = session.Children.Count, ["last_ref"] = last.Ref.ToString()
                }, last.At);
        }
    }
}
