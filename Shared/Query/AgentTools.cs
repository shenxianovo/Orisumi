using System.Text.Json;
using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Query.Day;

namespace Orisumi.Query;

internal static class AgentTools
{
    internal static void Read(string source, IReadOnlyList<FactStream> streams, AgentMetadata metadata, QueryRange range, EventSink events)
    {
        var ordered = streams.OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();
        switch (source)
        {
            case "codex": Codex(ordered, metadata, range, events); break;
            case "claude": Claude(ordered, metadata, range, events); break;
            case "antigravity": Antigravity(ordered, metadata, range, events); break;
        }
    }

    private static void Emit(EventSink events, FactStamp stamp, string session, long at, string tool,
        string input, long? end = null, long? exitCode = null, string? server = null, int? index = null)
    {
        var data = new JsonObject { ["tool"] = tool, ["session"] = session };
        if (server != null) data["server"] = server;
        if (index != null) data["index"] = index;
        if (input.Length > 0) data[tool == "CommandExecution" ? "command" : "arguments"] = EventSink.Summary(input);
        if (exitCode != null) data["exit_code"] = exitCode;
        events.Add(stamp.Ref.Source, "tool", at, input.Length == 0 ? tool : $"{tool} {input}", stamp, data, end, input);
    }

    // Resolve copies across all sessions before applying time bounds. A replay can have a new
    // session and timestamp, or be the only copy carrying an explicit call ID.
    private sealed record Call(string Session, string Entry, string? Id, long? Time, FactStamp Stamp,
        string Type, string? Content, long? End = null, Chain? Chain = null, int? Index = null, long? FirstObserved = null)
    {
        internal long At => Time ?? FirstObserved ?? Stamp.At;
        internal (bool, long, bool, bool, long) Priority => (Time == null, At, Chain?.Sidechain == true, End == null, Stamp.At);
    }

    private static IEnumerable<Call> Originals(List<Call> calls, QueryRange range)
    {
        // One row may link an already seen entry to an already seen ID. Join both groups
        // before emitting anything, even when that linking row is outside the query range.
        var entries = new Dictionary<(string, int?), int>();
        var ids = new Dictionary<string, int>();
        var parent = new int[calls.Count];
        int Root(int i)
        {
            while (i != parent[i])
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }
            return i;
        }

        void Join(int a, int b)
        {
            a = Root(a);
            b = Root(b);
            if (a == b) return;
            if (calls[a].Priority.CompareTo(calls[b].Priority) > 0) (a, b) = (b, a);
            parent[b] = a;
        }

        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            parent[i] = i;
            var key = (call.Entry, call.Index);
            if (!entries.TryAdd(key, i)) Join(entries[key], i);
            if (!string.IsNullOrEmpty(call.Id) && !ids.TryAdd(call.Id, i)) Join(ids[call.Id], i);
        }
        for (var i = 0; i < calls.Count; i++)
            if (parent[i] == i && range.Contains(calls[i].At)) yield return calls[i];
    }

    private static void Codex(FactStream[] streams, AgentMetadata metadata, QueryRange range, EventSink events)
    {
        var calls = new List<Call>();
        foreach (var stream in streams)
        foreach (var r in SegmentRows.Read(stream.Paths, """
            SELECT thread,item_type,item_id,src,call_id,coalesce(started_at,recorded_at,completed_at),
                   completed_at,content,at,seq
            FROM item WHERE item_type IN ('CommandExecution','FileChange','McpToolCall','WebSearch','Sleep',
                'ImageGeneration','ImageView','CollabAgentToolCall') ORDER BY seq
            """))
        {
            var time = r.Number(5);
            var stamp = new FactStamp(r.GetInt64(8), new("codex", stream.Id, r.GetInt64(9)));
            var entry = r.Text(2) is { Length: > 0 } itemId ? itemId :
                r.Text(3) is { Length: > 0 } src ? src : stamp.Ref.ToString();
            calls.Add(new(r.GetString(0), entry, r.Text(4), time, stamp, r.GetString(1),
                range.Contains(time ?? stamp.At) ? r.Text(7) : null, r.Number(6)));
        }

        foreach (var item in Originals(calls, range))
        {
            using var doc = JsonDocument.Parse(item.Content ?? "{}");
            var root = doc.RootElement;
            var tool = item.Type == "McpToolCall" ? Field(root, "tool").GetStringOrNull() ?? item.Type : item.Type;
            var input = item.Type switch
            {
                "CommandExecution" => Text(Field(root, "command")),
                "McpToolCall" => Text(Field(root, "arguments")),
                "FileChange" => Text(Field(root, "changes")),
                "WebSearch" => Arguments(root, "query", "queries"),
                "Sleep" => Arguments(root, "duration_ms"),
                "ImageGeneration" => Arguments(root, "prompt", "revised_prompt"),
                _ => ""
            };
            var code = Field(root, "exit_code");
            Emit(events, item.Stamp, metadata.Root(item.Session), item.At, tool, input, item.End,
                code.ValueKind == JsonValueKind.Number ? code.GetInt64() : null, Field(root, "server").GetStringOrNull());
        }
    }

    private sealed record Chain(string Session, bool Sidechain, string? Agent);

    private static void Claude(FactStream[] streams, AgentMetadata metadata, QueryRange range, EventSink events)
    {
        var calls = new List<Call>();
        var parents = new Dictionary<(Chain, string), string>();
        var results = new Dictionary<(Chain, string), List<(string Parent, long At)>>();
        foreach (var stream in streams)
        foreach (var r in SegmentRows.Read(stream.Paths, """
            SELECT session,uuid,parent_uuid,is_sidechain,agent_id,row_type,block_type,tool_use_id,created_at,at,seq,content,raw_zstd
            FROM event WHERE parent_uuid IS NOT NULL OR block_type IN ('tool_use','tool_result') OR raw_zstd IS NOT NULL
            ORDER BY seq
            """))
        {
            var chain = new Chain(r.GetString(0), r.GetBoolean(3), r.Text(4));
            var uuid = r.GetString(1);
            var parent = r.Text(2);
            if (!string.IsNullOrEmpty(parent)) parents[(chain, uuid)] = parent;
            var role = r.Text(5);
            if (role is not ("assistant" or "user")) continue;
            var time = r.Number(8);
            void Block(string? type, string? id, string? content, int? index)
            {
                if (role == "assistant" && type == "tool_use")
                {
                    var stamp = new FactStamp(r.GetInt64(9), new("claude", stream.Id, r.GetInt64(10)));
                    calls.Add(new(chain.Session, uuid, id, time, stamp, type, content, Chain: chain, Index: index));
                }
                if (role == "user" && type == "tool_result" && id != null && time is long at && parent is { Length: > 0 })
                {
                    if (!results.TryGetValue((chain, id), out var ends)) results.Add((chain, id), ends = []);
                    ends.Add((parent, at));
                }
            }

            // The indexed block may be text followed by several tool uses or results in the raw message.
            if (!r.IsDBNull(12))
            {
                using var doc = JsonDocument.Parse(RawJson.Read((byte[])r.GetValue(12)));
                var blocks = Field(Field(doc.RootElement, "message"), "content");
                if (blocks.ValueKind == JsonValueKind.Array)
                {
                    var index = 0;
                    foreach (var block in blocks.EnumerateArray())
                    {
                        var type = Field(block, "type").GetStringOrNull();
                        if (type == "tool_use") Block(type, Field(block, "id").GetStringOrNull(), block.GetRawText(), index);
                        if (type == "tool_result") Block(type, Field(block, "tool_use_id").GetStringOrNull(), null, index);
                        index++;
                    }
                    continue;
                }
            }
            if (r.Text(6) is "tool_use" or "tool_result") Block(r.Text(6), r.Text(7), r.Text(11), null);
        }

        foreach (var call in Originals(calls, range))
        {
            using var doc = JsonDocument.Parse(call.Content ?? "{}");
            var name = Field(doc.RootElement, "name").GetStringOrNull() ?? "tool_use";
            long? end = null;
            if (call.Id != null && results.TryGetValue((call.Chain!, call.Id), out var ends))
                foreach (var result in ends)
                    if (result.At >= call.At && (end == null || result.At < end) && DescendsFrom(call, result.Parent))
                        end = result.At;
            Emit(events, call.Stamp, metadata.Root(call.Session), call.At, name, Text(Field(doc.RootElement, "input")), end, index: call.Index);
        }

        bool DescendsFrom(Call call, string parent)
        {
            if (parent == call.Entry) return true;
            var visited = new HashSet<string>();
            while (visited.Add(parent) && parents.TryGetValue((call.Chain!, parent), out var next))
            {
                if (next == call.Entry) return true;
                parent = next;
            }
            return false;
        }
    }

    private static void Antigravity(FactStream[] streams, AgentMetadata metadata, QueryRange range, EventSink events)
    {
        var candidates = new List<Call>();
        foreach (var (step, stream) in AgentEvents.FinalSteps(streams, includeTools: true))
        {
            if (step.Tools is not { } tools) continue;
            using var names = JsonDocument.Parse(tools.Names);
            using var raw = tools.Raw == null ? null : JsonDocument.Parse(RawJson.Read(tools.Raw));
            var calls = raw == null ? default : Field(raw.RootElement, "tool_calls");
            var stamp = new FactStamp(tools.Observed, new("antigravity", stream, tools.Seq));
            var entryKey = $"{step.Conversation}/{step.Index}";
            var index = 0;
            foreach (var entry in names.RootElement.EnumerateArray())
            {
                var tool = entry.GetProperty("name").GetString()!;
                var call = calls.ValueKind == JsonValueKind.Array && index < calls.GetArrayLength() ? calls[index] : default;
                if (Field(call, "name").GetStringOrNull() != tool) call = default;
                var id = Field(call, "id").GetStringOrNull();
                var input = range.Contains(step.At) ? Text(Field(call, "args")) : null;
                candidates.Add(new(step.Conversation, entryKey, id, step.Created, stamp, tool, input,
                    Index: index++, FirstObserved: step.FirstObserved));
            }
        }
        foreach (var call in Originals(candidates, range))
            Emit(events, call.Stamp, metadata.Root(call.Session), call.At, call.Type, call.Content ?? "", index: call.Index);
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? GetStringOrNull(this JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Arguments(JsonElement obj, params string[] names) =>
        string.Join(' ', obj.EnumerateObject().Where(p => names.Contains(p.Name)).Select(p => $"{p.Name}={Text(p.Value)}"));

    // Search decoded strings, including newlines and non-ASCII text escaped inside nested arguments.
    private static string Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => string.Join(' ', value.EnumerateObject().Select(p => $"{p.Name}={Text(p.Value)}")),
        JsonValueKind.Array => string.Join(' ', value.EnumerateArray().Select(Text)),
        _ => value.ToString()
    };
}
