using Orisumi.Capture.Segments;

namespace Orisumi.Query;

internal static class ChatGptMessages
{
    private record struct Revision(long? Updated, long Observed, FactRef? Address, string? Parts)
    {
        internal readonly (long?, long) Priority => (Updated, Observed);
    }

    private sealed class Message
    {
        internal string? Previous, Parent, Role, Automation;
        internal long? Created;
        internal long PreviousAt, ParentAt, AutomationAt;
        internal Revision Body;
        internal bool Anchor;
    }

    // A cached page can start mid-thread. Fold the links across segments before applying the time filter.
    // An older branch stays addressable by ref but must not be spliced into the current dialogue.
    internal static IEnumerable<SaidMessage> Read(IReadOnlyList<FactStream> streams, QueryRange range, bool replies,
        FactRef? anchor, HashSet<string>? family, bool includeText = true)
    {
        var heads = new Dictionary<string, (long Updated, long Observed, string Tail)>();
        var conversations = new Dictionary<string, Dictionary<string, Message>>();
        string? anchorId = null;
        foreach (var stream in streams)
        {
            var pointers = new Dictionary<string, (long Time, string? Tail)>();
            foreach (var row in SegmentRows.Read(stream.Paths, """
                SELECT key,detail_at,at,current_message FROM conversation
                WHERE detail_at IS NOT NULL OR current_message IS NOT NULL ORDER BY seq
                """))
            {
                var id = row.GetString(0);
                if (family != null && !family.Contains(id)) continue;
                var previousPointer = pointers.GetValueOrDefault(id);
                var updated = row.Number(1) ?? previousPointer.Time;
                var tail = row.Text(3) ?? previousPointer.Tail;
                pointers[id] = (updated, tail);
                if (tail == null) continue;
                var observed = row.GetInt64(2);
                if (!heads.TryGetValue(id, out var previous) || (updated, observed).CompareTo((previous.Updated, previous.Observed)) >= 0)
                    heads[id] = (updated, observed, tail);
            }
            // Source timestamps and bodies can arrive in separate patches. Fold within a stream before
            // comparing revisions across streams, keeping the address of the row that supplied the body.
            var revisions = new Dictionary<Message, Revision>();
            foreach (var row in SegmentRows.Read(stream.Paths, $"""
                SELECT key,previous_message,role,created_at,at,seq,automation_id,parent_id,
                    {(includeText ? "json_extract(content,'$.parts')" : "CASE WHEN content IS NOT NULL THEN 1 END")},updated_at
                FROM message ORDER BY seq
                """))
            {
                var key = row.GetString(0);
                var slash = key.IndexOf('/');
                if (slash < 1 || family != null && !family.Contains(key[..slash])) continue;
                var session = key[..slash];
                var id = key[(slash + 1)..];
                if (!conversations.TryGetValue(session, out var messages)) conversations.Add(session, messages = new());
                if (!messages.TryGetValue(id, out var item)) messages.Add(id, item = new());
                var address = new FactRef("chatgpt", stream.Id, row.GetInt64(5));
                if (address == anchor) { item.Anchor = true; anchorId = id; }
                var at = row.GetInt64(4);
                // The newest body and the most recent known link can come from different streams.
                // A page missing the link cannot clear one supplied by an earlier tree.
                item.Role ??= row.Text(2);
                item.Created ??= row.Number(3);
                if (at >= item.PreviousAt && row.Text(1) is { } previous)
                    (item.Previous, item.PreviousAt) = (previous, at);
                if (at >= item.ParentAt && row.Text(7) is { } parent)
                    (item.Parent, item.ParentAt) = (parent, at);
                if (at >= item.AutomationAt && row.Text(6) is { } automation)
                    (item.Automation, item.AutomationAt) = (automation, at);
                var revision = revisions.GetValueOrDefault(item);
                revision.Updated = row.Number(9) ?? revision.Updated ?? row.Number(3);
                if (!row.IsDBNull(8))
                    revision = new(revision.Updated, at, address, includeText ? row.Text(8) : null);
                revisions[item] = revision;
                if (revision.Address != null && (item.Body.Address == null || revision.Priority.CompareTo(item.Body.Priority) >= 0))
                    item.Body = revision;
            }
        }

        foreach (var (session, messages) in conversations)
        {
            // A preceding page can arrive later, with the actual parent now known to be visible.
            foreach (var node in messages.Values)
                if (node.Previous == null && node.Parent != null && messages.ContainsKey(node.Parent)) node.Previous = node.Parent;

            List<string> PathTo(string? tail)
            {
                var path = new List<string>();
                var seen = new HashSet<string>();
                while (!string.IsNullOrEmpty(tail) && seen.Add(tail) && messages.TryGetValue(tail, out var node))
                {
                    path.Add(tail);
                    tail = node.Previous;
                }
                path.Reverse();
                return path;
            }

            var chain = PathTo(heads.GetValueOrDefault(session).Tail);
            if (anchorId != null && !chain.Contains(anchorId))
            {
                // On an inactive branch follow descendants only as long as there is a single continuation.
                var children = messages.Where(p => !string.IsNullOrEmpty(p.Value.Previous)).ToLookup(p => p.Value.Previous, p => p.Key);
                var tail = anchorId;
                var seen = new HashSet<string>();
                while (seen.Add(tail) && children[tail].Count() == 1) tail = children[tail].First();
                chain = PathTo(tail);
            }
            foreach (var id in chain)
            {
                var item = messages[id];
                var reply = item.Role == "assistant";
                var body = item.Body;
                if (body.Address != null && item.Created is long at && range.Contains(at) && (item.Role == "user" || reply && replies))
                {
                    var text = body.Parts == null ? "" : SaidMessages.PartsText(body.Parts);
                    if (!includeText || !string.IsNullOrWhiteSpace(text))
                        yield return new(session, id, at, reply, null, text, body.Address, body.Observed, item.Anchor,
                            Automation: !reply && !string.IsNullOrEmpty(item.Automation));
                }
            }
        }
    }
}
