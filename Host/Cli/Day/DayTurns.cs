using Orisumi.Capture.Segments;

namespace Orisumi.Cli.Day;

internal static class DayTurns
{
    // Resolve complete turns before clipping. A query may start and end between two messages.
    internal static void Read(string source, IReadOnlyList<FactStream> streams, DeviceDays days, AgentMetadata metadata)
    {
        streams = streams.OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();
        switch (source)
        {
            case "codex": Codex(streams, days); break;
            case "claude": Claude(streams, days, metadata); break;
            case "antigravity": Antigravity(streams, days, metadata); break;
        }
    }

    private static void Codex(IReadOnlyList<FactStream> streams, DeviceDays days)
    {
        var starts = new Dictionary<string, (long Start, FactStamp Stamp)>();
        var ends = new Dictionary<string, (long End, long Observed)>();
        foreach (var stream in streams)
        foreach (var r in SegmentRows.Read(stream.Paths, """
            SELECT key,started_at,ended_at,at,seq FROM turn
            WHERE started_at < $to OR ended_at > $from ORDER BY seq
            """, days.Range.From, days.Range.To))
        {
            var key = r.GetString(0);
            if (r.Number(1) is long start && (!starts.TryGetValue(key, out var prior) || prior.Stamp.At > r.GetInt64(3)))
                starts[key] = (start, new(r.GetInt64(3), new("codex", stream.Id, r.GetInt64(4))));
            if (r.Number(2) is long end && (!ends.TryGetValue(key, out var previous) || previous.Observed > r.GetInt64(3)))
                ends[key] = (end, r.GetInt64(3));
        }
        foreach (var (key, (start, stamp)) in starts)
            if (ends.TryGetValue(key, out var completion)) days.Accompany(start, completion.End, "agent_running", stamp.Ref);
    }

    private static void Claude(IReadOnlyList<FactStream> streams, DeviceDays days, AgentMetadata metadata)
    {
        var sessions = new Dictionary<string, List<(long At, FactStamp? Input, bool Finished)>>();
        foreach (var stream in streams)
        foreach (var r in SegmentRows.Read(stream.Paths, """
            SELECT session,created_at,row_type='user' AND block_type IS NOT 'tool_result',at,seq,row_type='system'
            FROM event WHERE is_sidechain=0 AND created_at IS NOT NULL AND (
                (row_type='user' AND block_type IS NOT 'tool_result') OR
                (row_type='system' AND block_type='turn_duration') OR
                ((row_type='assistant' OR block_type='tool_result') AND created_at > $from))
            """, days.Range.From))
        {
            var id = r.GetString(0);
            if (!sessions.TryGetValue(id, out var rows)) sessions.Add(id, rows = []);
            var input = r.GetBoolean(2) ? new FactStamp(r.GetInt64(3), new("claude", stream.Id, r.GetInt64(4))) : null;
            rows.Add((r.GetInt64(1), input, r.GetBoolean(5)));
        }
        foreach (var (id, rows) in sessions)
        {
            if (metadata.Root(id) != id) continue;
            // Notifications also start turns. Only the prompt count uses the narrower human-input filter.
            var turn = new Turn(days);
            foreach (var (at, input, finished) in rows.OrderBy(r => r.At).ThenByDescending(r => r.Input?.At))
            {
                if (input != null) turn.Begin(at, input.Ref);
                else if (finished) turn.Finish(at);
                else turn.Output(at);
            }
            turn.Finish();
        }
    }

    private static void Antigravity(IReadOnlyList<FactStream> streams, DeviceDays days, AgentMetadata metadata)
    {
        var steps = new Dictionary<(string Conversation, long Index), (AgentEvents.Step Step, string Stream)>();
        foreach (var stream in streams)
        foreach (var step in AgentEvents.AntigravitySteps(stream.Paths, long.MaxValue, includeContent: false))
        {
            var key = (step.Conversation, step.Index);
            if (!steps.TryGetValue(key, out var prior) || prior.Stream == stream.Id ||
                step.FirstObserved < prior.Step.FirstObserved) steps[key] = (step, stream.Id);
        }
        foreach (var conversation in steps.Values.GroupBy(s => s.Step.Conversation))
        {
            if (metadata.Root(conversation.Key) != conversation.Key) continue;
            var turn = new Turn(days);
            foreach (var (step, stream) in conversation.OrderBy(s => s.Step.Index))
                if (step.Type is "USER_INPUT" or "SYSTEM_MESSAGE") turn.Begin(step.At, new("antigravity", stream, step.FirstSeq));
                else if (step.Type is "PLANNER_RESPONSE" or "GENERIC") turn.Output(step.At);
            turn.Finish();
        }
    }

    private sealed class Turn(DeviceDays days)
    {
        private long start, last;
        private FactRef? prompt;

        internal void Begin(long at, FactRef input)
        {
            Finish();
            (start, last, prompt) = (at, at, input);
        }

        // Step order is authoritative even when a fallback observation time is later than the next step.
        internal void Output(long at) => last = at;

        internal void Finish(long? at = null)
        {
            var end = at ?? last;
            if (prompt != null && start < end) days.Accompany(start, end, "agent_running", prompt);
            prompt = null;
        }
    }
}
