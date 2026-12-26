using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Query;

internal sealed record SaidMessage(string Session, string Key, long At, bool Reply, string? Via, string Text,
    FactRef Ref, long Observed, bool Anchor, bool Sidechain = false, bool Automation = false,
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
        if (source == "chatgpt") return ChatGptMessages.Read(streams, range, replies, anchor, family);
        if (source == "antigravity") return Antigravity(streams, range, replies, anchor, family);
        var messages = new Dictionary<(string Root, string Key, bool Reply), SaidMessage>();
        foreach (var stream in streams)
        {
            var rows = source switch
            {
                "claude" => Claude(stream, metadata, range, replies, agents, anchor, family),
                "codex" => Codex(stream, metadata, range, replies, anchor, family),
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            foreach (var message in rows)
            {
                if (message.Reply && string.IsNullOrWhiteSpace(message.Text)) continue;
                // A Codex child thread copies its parent's messages with the same item IDs, so the key is per root.
                var key = (metadata.Root(message.Session), message.Key, message.Reply);
                // Replays can contain different subsets of the same message. Prefer the fullest, then the earliest.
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
        foreach (var r in SegmentRows.Read(stream.Paths, $"""
            SELECT session,uuid,created_at,seq,row_type,prompt_source,is_sidechain,
                json_extract(content,'$.parts'),{AgentEvents.ClaudePromptSql},at,
                coalesce(entrypoint='sdk-cli',0) OR json_extract(content,'$.not_typed') IS 1
            FROM event WHERE created_at >= $from AND created_at < $to
                AND row_type IN ('user','assistant') AND json_type(content,'$.parts')='array'
            ORDER BY seq
            """, range.From, range.To))
        {
            var session = r.GetString(0);
            if (family != null && !family.Contains(session)) continue;
            var sidechain = r.GetBoolean(6);
            if (sidechain && !agents) continue;
            var reply = r.GetString(4) == "assistant";
            if (reply ? !replies : !r.GetBoolean(8) && !(agents && (sidechain || metadata.Root(session) != session))) continue;
            var address = new FactRef("claude", stream.Id, r.GetInt64(3));
            yield return new(session, r.GetString(1), r.GetInt64(2), reply, r.Text(5), PartsText(r.GetString(7)),
                address, r.GetInt64(9), address == anchor, Sidechain: sidechain, Dispatched: r.GetBoolean(10));
        }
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
            var text = CodexText(r.Text(7));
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

    internal static string PartsText(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return MessageParts.Text(doc.RootElement);
    }

    private static string CodexText(string? content)
    {
        if (content == null) return "";
        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return content;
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
