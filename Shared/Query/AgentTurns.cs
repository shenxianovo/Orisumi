using Orisumi.Capture.Segments;

namespace Orisumi.Query;

internal static class AgentTurns
{
    // Resolve complete turns before clipping. A query may start and end between two messages.
    internal static IEnumerable<Interval<AgentTurn>> Read(string source, IReadOnlyList<FactStream> streams, QueryRange range, AgentMetadata metadata)
    {
        streams = streams.OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();
        var turns = source switch
        {
            "codex" => Codex(streams, range),
            "chatgpt" => Enumerable.Empty<Interval<AgentTurn>>(),
            "claude" => Claude(streams, range, metadata),
            "antigravity" => Antigravity(streams, metadata),
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        return turns.Where(turn => turn.Start < range.To && turn.End > range.From);
    }

    private static IEnumerable<Interval<AgentTurn>> Codex(IReadOnlyList<FactStream> streams, QueryRange range)
    {
        var starts = new Dictionary<string, (long Start, FactStamp Stamp)>();
        var ends = new Dictionary<string, (long End, long Observed)>();
        foreach (var stream in streams)
        foreach (var r in SegmentRows.Read(stream.Paths, """
            SELECT key,started_at,ended_at,at,seq FROM turn
            WHERE started_at < $to OR ended_at > $from ORDER BY seq
            """, range.From, range.To))
        {
            var key = r.GetString(0);
            if (r.Number(1) is long start && (!starts.TryGetValue(key, out var prior) || prior.Stamp.At > r.GetInt64(3)))
                starts[key] = (start, new(r.GetInt64(3), new("codex", stream.Id, r.GetInt64(4))));
            if (r.Number(2) is long end && (!ends.TryGetValue(key, out var previous) || previous.Observed > r.GetInt64(3)))
                ends[key] = (end, r.GetInt64(3));
        }
        foreach (var (key, (start, stamp)) in starts)
            if (ends.TryGetValue(key, out var completion) && start < completion.End)
                yield return new(start, completion.End, new(key.Split('/', 2)[0], key), stamp);
    }

    private static IEnumerable<Interval<AgentTurn>> Claude(IReadOnlyList<FactStream> streams, QueryRange range, AgentMetadata metadata)
    {
        var sessions = new Dictionary<string, List<(long At, FactStamp? Input, bool Finished)>>();
        foreach (var stream in streams)
        foreach (var r in SegmentRows.Read(stream.Paths, """
            SELECT session,created_at,row_type='user' AND block_type IS NOT 'tool_result',at,seq,row_type='system'
            FROM event WHERE is_sidechain=0 AND created_at IS NOT NULL AND (
                (row_type='user' AND block_type IS NOT 'tool_result') OR
                (row_type='system' AND block_type='turn_duration') OR
                ((row_type='assistant' OR block_type='tool_result') AND created_at > $from))
            """, range.From))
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
            var turn = new Turn(id);
            foreach (var (at, input, finished) in rows.OrderBy(r => r.At).ThenByDescending(r => r.Input?.At))
            {
                if (input != null) turn.Begin(at, input);
                else if (finished) turn.Finish(at);
                else turn.Output(at);
            }
            turn.Finish();
            foreach (var span in turn.Spans) yield return span;
        }
    }

    private static IEnumerable<Interval<AgentTurn>> Antigravity(IReadOnlyList<FactStream> streams, AgentMetadata metadata)
    {
        var steps = AgentEvents.FinalSteps(streams)
            .GroupBy(s => (s.Step.Conversation, s.Step.Index))
            .Select(group => group.MinBy(s => s.Step.FirstObserved));
        foreach (var conversation in steps.GroupBy(s => s.Step.Conversation))
        {
            if (metadata.Root(conversation.Key) != conversation.Key) continue;
            var turn = new Turn(conversation.Key);
            foreach (var (step, stream) in conversation.OrderBy(s => s.Step.Index))
                if (step.Type is "USER_INPUT" or "SYSTEM_MESSAGE") turn.Begin(step.At, new(step.FirstObserved, new("antigravity", stream, step.FirstSeq)));
                else if (step.Type is "PLANNER_RESPONSE" or "GENERIC") turn.Output(step.At);
            turn.Finish();
            foreach (var span in turn.Spans) yield return span;
        }
    }

    private sealed class Turn(string session)
    {
        internal List<Interval<AgentTurn>> Spans { get; } = [];
        private long start, last;
        private FactStamp? prompt;

        internal void Begin(long at, FactStamp input)
        {
            Finish();
            (start, last, prompt) = (at, at, input);
        }

        // Step order is authoritative even when a fallback observation time is later than the next step.
        internal void Output(long at) => last = at;

        internal void Finish(long? at = null)
        {
            var end = at ?? last;
            if (prompt != null && start < end) Spans.Add(new(start, end, new(session, null), prompt));
            prompt = null;
        }
    }
}
