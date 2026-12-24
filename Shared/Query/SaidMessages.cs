using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orisumi.Capture.Segments;

namespace Orisumi.Query;

internal sealed record SaidMessage(string Session, string Key, long At, bool Reply, string? Via, string Text,
    FactRef Ref, long Observed, bool Anchor, bool Sidechain = false, bool Whole = false, bool Automation = false,
    bool Dispatched = false);

internal static class SaidMessages
{
    internal sealed record Line(SaidMessage Message, string Device, string? DeviceName, string Root, AgentMetadata.Session Info, string? Via, bool Visible);

    internal static IEnumerable<Line> Lines(FactDevice device, string source, IReadOnlyList<FactStream> streams, AgentMetadata metadata,
        QueryRange range, bool replies, bool agents, FactRef? anchor = null, HashSet<string>? family = null)
    {
        foreach (var item in Read(source, streams, metadata, range, replies || anchor != null, agents || anchor != null, anchor, family))
        {
            var message = source == "claude" && !item.Reply ? ClaudeInput(item) : item;
            var root = metadata.Root(message.Session);
            var agent = message.Sidechain ? "sidechain" : message.Automation ? "automation" :
                root != message.Session || AgentMetadata.IsSubagent(message.Via) ? "subagent" :
                message.Dispatched ? "exec" : null;
            var via = agent == null ? message.Via : "agent:" + agent;
            var visible = (replies || !message.Reply) && (agents || agent == null);
            if (visible || message.Anchor)
                yield return new(message, device.Key, device.Name, root, metadata.Get(root), message.Reply ? null : via, visible);
        }
    }

    private static SaidMessage ClaudeInput(SaidMessage message)
    {
        var text = message.Text;
        if (text.Contains("<system-reminder>", StringComparison.Ordinal))
        {
            var stripped = Regex.Replace(text, "<system-reminder>.*?</system-reminder>", "", RegexOptions.Singleline);
            if (string.IsNullOrWhiteSpace(stripped)) return message with { Dispatched = true };
            if (stripped != text) message = message with { Text = stripped.Trim() };
        }
        return message.Text.TrimStart().StartsWith("Background (from the session that started this one):", StringComparison.Ordinal)
            ? message with { Dispatched = true } : message;
    }

    private static IEnumerable<SaidMessage> Read(string source, IReadOnlyList<FactStream> streams, AgentMetadata metadata,
        QueryRange range, bool replies, bool agents, FactRef? anchor, HashSet<string>? family)
    {
        if (source == "antigravity") return Antigravity(streams, range, replies, anchor, family);
        var messages = new Dictionary<(string Root, string Key, bool Reply), SaidMessage>();
        foreach (var stream in streams)
        {
            var rows = source == "claude" ? Claude(stream, metadata, range, replies, agents, anchor, family)
                : Codex(stream, metadata, range, replies, anchor, family);
            foreach (var message in rows)
            {
                if (message.Reply && string.IsNullOrWhiteSpace(message.Text)) continue;
                // A Codex child thread copies its parent's messages with the same item IDs, so the key is per root.
                var key = (metadata.Root(message.Session), message.Key, message.Reply);
                // Replayed copies differ only when a stream lacks the raw line and kept a single block; keep the
                // fuller text, then the original (earliest) copy.
                if (!messages.TryGetValue(key, out var previous)) messages.Add(key, message);
                else messages[key] = (message.Text.Length > previous.Text.Length ||
                    message.Text.Length == previous.Text.Length && message.At < previous.At ? message : previous)
                    with { Anchor = message.Anchor || previous.Anchor };
            }
        }
        return messages.Values;
    }

    private static IEnumerable<SaidMessage> Claude(FactStream stream, AgentMetadata metadata, QueryRange range,
        bool replies, bool agents, FactRef? anchor, HashSet<string>? family)
    {
        var blocks = new Dictionary<(string Session, string Uuid), List<SaidMessage>>();
        foreach (var r in SegmentRows.Read(stream.Paths, $"""
            SELECT session,uuid,created_at,seq,row_type,block_type,prompt_source,is_sidechain,
              -- A hidden harness notice keeps a marker without text.
              CASE WHEN block_type <> 'text' OR json_extract(content,'$.text') IS NOT NULL THEN content END,
              {AgentEvents.ClaudePromptSql},raw_zstd,at,coalesce(entrypoint='sdk-cli',0) OR (block_type IN ('text','image','document') AND json_extract(content,'$.not_typed') IS 1)
            FROM event WHERE created_at >= $from AND created_at < $to ORDER BY seq
            """, range.From, range.To))
        {
            var session = r.GetString(0);
            if (family != null && !family.Contains(session)) continue;
            var at = r.GetInt64(2);
            var reply = r.Text(4) == "assistant";
            var type = r.Text(5);
            var via = r.Text(6);
            var sidechain = r.GetBoolean(7);
            if (sidechain && !agents) continue;
            if (reply)
            {
                if (!replies || type != "text" || r.IsDBNull(8)) continue;
            }
            else
            {
                if (r.Text(4) != "user" || type is not ("text" or "image" or "document")) continue;
                if (r.GetInt64(9) == 0 && !(agents && !r.IsDBNull(8) && (sidechain || metadata.Root(session) != session))) continue;
            }
            var uuid = r.GetString(1);
            var address = new FactRef("claude", stream.Id, r.GetInt64(3));
            // content keeps one block per row; the raw line has every block, e.g. an IDE notice before the typed text.
            var whole = !reply && !r.IsDBNull(10);
            var text = whole ? RawText(RawJson.Read((byte[])r.GetValue(10)))
                : type is "image" or "document" ? $"[{type}]" : MessageText(r.Text(8), claude: true);
            if (!blocks.TryGetValue((session, uuid), out var group)) blocks.Add((session, uuid), group = []);
            group.Add(new(session, uuid, at, reply, via, text, address, r.GetInt64(11), address == anchor, Sidechain: sidechain, Whole: whole,
                Dispatched: r.GetBoolean(12)));
        }
        return blocks.Values.Select(group => group[0] with
        {
            Text = group.FirstOrDefault(block => block.Whole)?.Text ?? string.Join('\n', group.Select(block => block.Text)),
            Anchor = group.Any(block => block.Anchor)
        });
    }

    private static IEnumerable<SaidMessage> Codex(FactStream stream, AgentMetadata metadata, QueryRange range, bool replies, FactRef? anchor, HashSet<string>? family)
    {
        var types = replies ? "('UserMessage','AgentMessage')" : "('UserMessage')";
        foreach (var r in SegmentRows.Read(stream.Paths, $"""
            SELECT thread,item_id,src,turn_id,coalesce(completed_at,recorded_at,started_at) AS activity,seq,item_type,content,at
            FROM item WHERE item_type IN {types} AND activity >= $from AND activity < $to ORDER BY seq
            """, range.From, range.To))
        {
            var session = r.GetString(0);
            if (family != null && !family.Contains(session)) continue;
            var at = r.GetInt64(4);
            var key = AgentEvents.CodexKey(r.Text(1), r.Text(2), r.Text(3), at);
            var address = new FactRef("codex", stream.Id, r.GetInt64(5));
            var via = metadata.Get(session).ThreadSource;
            var reply = r.GetString(6) == "AgentMessage";
            var text = MessageText(r.Text(7), claude: false);
            var automation = false;
            if (!reply) text = CodexInput(text, out automation);
            yield return new(session, key, at, reply, via, text, address, r.GetInt64(8), address == anchor,
                Automation: automation, Dispatched: via == "exec");
        }
    }

    private static IEnumerable<SaidMessage> Antigravity(IReadOnlyList<FactStream> streams, QueryRange range, bool replies, FactRef? anchor, HashSet<string>? family)
    {
        var steps = new Dictionary<(string Conversation, long Index), (AgentEvents.Step Step, string Stream, bool Anchor)>();
        foreach (var stream in streams)
        foreach (var step in AgentEvents.AntigravitySteps(stream.Paths, long.MaxValue, includeContent: true, family))
        {
            var key = (step.Conversation, step.Index);
            var match = anchor?.Stream == stream.Id && anchor.Seq == step.Seq;
            if (steps.TryGetValue(key, out var prev))
            {
                match |= prev.Anchor;
                if (prev.Stream != stream.Id && prev.Step.Observed >= step.Observed)
                {
                    steps[key] = (prev.Step, prev.Stream, match);
                    continue;
                }
            }
            steps[key] = (step, stream.Id, match);
        }
        foreach (var (step, stream, match) in steps.Values)
        {
            if (step.At < range.From || step.At >= range.To) continue;
            var reply = step.Type == "PLANNER_RESPONSE";
            if (step.Type != "USER_INPUT" && !(reply && replies && !string.IsNullOrWhiteSpace(step.Content))) continue;
            var address = new FactRef("antigravity", stream, step.FirstSeq);
            var text = step.Content ?? "";
            var start = text.IndexOf("<USER_REQUEST>", StringComparison.Ordinal);
            if (!reply && start >= 0)
            {
                start += "<USER_REQUEST>".Length;
                var end = text.IndexOf("</USER_REQUEST>", start, StringComparison.Ordinal);
                if (end >= start) text = text[start..end].Trim();
            }
            yield return new(step.Conversation, step.Index.ToString(CultureInfo.InvariantCulture), step.At, reply, step.Source,
                text, address, step.FirstObserved, match);
        }
    }

    // Codex Desktop wraps what the person said: a voice turn handed to the agent carries the spoken request in
    // <input> next to the whole transcript, and context sections (mentioned files, in-app browser state) come
    // before "## My request:". The full text stays available through show.
    private static string CodexInput(string text, out bool automation)
    {
        const string request = "## My request:";
        const string open = "<send_user_message_question_reply>", close = "</send_user_message_question_reply>";
        var trimmed = text.TrimStart();
        automation = trimmed.StartsWith("<heartbeat>", StringComparison.Ordinal);
        if (trimmed.StartsWith(open, StringComparison.Ordinal) && trimmed.TrimEnd().EndsWith(close, StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed.TrimEnd()[open.Length..^close.Length]);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return text;
                var answers = new List<string>();
                foreach (var item in doc.RootElement.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("answer", out var value) &&
                        value.ValueKind == JsonValueKind.String && value.GetString() is { } answer && !string.IsNullOrWhiteSpace(answer))
                        answers.Add(answer);
                return answers.Count > 0 ? string.Join('\n', answers) : text;
            }
            catch (JsonException) { return text; }
        }
        if (trimmed.StartsWith("<realtime_delegation>", StringComparison.Ordinal))
        {
            var body = trimmed["<realtime_delegation>".Length..].TrimStart();
            if (body.StartsWith("<source>", StringComparison.Ordinal) &&
                body.IndexOf("</source>", "<source>".Length, StringComparison.Ordinal) is int end and >= 0)
                automation = body["<source>".Length..end].Trim() == "transcript_tail_flush";
            if (Between(trimmed, "<input>", "</input>") is { } input) return input.Trim();
        }
        var at = trimmed.IndexOf(request, StringComparison.Ordinal);
        if (at >= 0 && (trimmed.StartsWith('#') || trimmed.StartsWith("<in-app-browser-context", StringComparison.Ordinal)))
            return trimmed[(at + request.Length)..].Trim();
        return text;

        static string? Between(string value, string open, string close)
        {
            var start = value.IndexOf(open, StringComparison.Ordinal);
            var stop = start < 0 ? -1 : value.IndexOf(close, start + open.Length, StringComparison.Ordinal);
            return stop < 0 ? null : value[(start + open.Length)..stop];
        }
    }

    private static string RawText(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var content = doc.RootElement.GetProperty("message").GetProperty("content");
        return content.ValueKind == JsonValueKind.String ? content.GetString()! : string.Join('\n', content.EnumerateArray()
            .Where(block => block.GetProperty("type").GetString() is "text" or "image" or "document")
            .Select(block => block.GetProperty("type").GetString() == "text" ? block.GetProperty("text").GetString() : $"[{block.GetProperty("type").GetString()}]"));
    }

    private static string MessageText(string? content, bool claude)
    {
        if (content == null) return "";
        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return content;
            if (claude) return String(root, "text") ?? content;
            if (!root.TryGetProperty("content", out var parts) || parts.ValueKind != JsonValueKind.Array) return content;
            return string.Join('\n', parts.EnumerateArray().Select(part => String(part, "type")?.ToLowerInvariant() switch
            {
                "text" => String(part, "text") ?? part.GetRawText(),
                "image" or "local_image" => "[image]",
                "document" => "[document]",
                _ => part.GetRawText()
            }));
        }
        catch (JsonException) { return content; }

        static string? String(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    }
}
