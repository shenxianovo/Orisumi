using System.Globalization;
using System.Text;
using System.Text.Json;
using Orisumi.Capture.Segments;
using ZstdSharp;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Storage;

namespace Orisumi.Collectors.Claude;

public static partial class ClaudeCollector
{
    private const string Source = "claude";
    internal static readonly Collector Collector = new(Source, typeof(ClaudeCollector).Assembly);

    private static int Import(SegmentRound round, string projects, IReadOnlyCollection<string>? changedPaths,
        CancellationToken stop, out long bytesRead, out long recordsRead)
    {
        var ids = new Dictionary<string, HashSet<string>>();
        var totals = new Dictionary<string, Dictionary<string, UsageProgress>>();
        var recordsWritten = 0;
        using var compressor = new Compressor();
        var reader = new TranscriptReader(round, stop);
        reader.Read(projects, changedPaths, (path, lineNumber, row, utf8, acceptLine) =>
        {
            var record = ReadRecord(row, TranscriptReader.AgentSource(projects, path));
            if (record is null || !acceptLine()) return;
            var session = record.SessionId;
            var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var previous = round.GetState("session", session)?.Values;
            var patch = new Dictionary<string, object?>();
            var parent = previous?.GetValueOrDefault("parent_session") as string;
            if (parent == null || parent.Length == 0 && record.ParentSessionId != null)
                patch["parent_session"] = record.ParentSessionId ?? "";
            if (record.Title is { } title && !Equals(title.Value, previous?.GetValueOrDefault(title.Kind)))
                patch[title.Kind] = title.Value;
            if (patch.Count > 0) round.WriteState("session", session, "set", at, "replay", patch);

            var duplicateEvent = false;
            if (record.Event is { } entry)
            {
                if (!ids.TryGetValue(session, out var seen))
                    ids[session] = seen = round.GetProgress("uuids:" + session) is { } saved
                        ? JsonSerializer.Deserialize(saved, ClaudeJson.Default.HashSetString)! : [];
                if (seen.Add(entry.Uuid))
                {
                    round.WriteEvent("event", at, new Dictionary<string, object?>
                    {
                        ["session"] = session, ["uuid"] = entry.Uuid, ["parent_uuid"] = entry.ParentUuid,
                        ["row_type"] = entry.RowType, ["block_type"] = entry.BlockType, ["created_at"] = entry.CreatedAt,
                        ["cwd"] = entry.Cwd, ["git_branch"] = entry.GitBranch, ["entrypoint"] = entry.Entrypoint,
                        ["response_id"] = entry.ResponseId, ["prompt_source"] = entry.PromptSource,
                        ["permission_mode"] = entry.PermissionMode, ["tool_use_id"] = entry.ToolUseId,
                        ["is_sidechain"] = entry.IsSidechain, ["agent_id"] = entry.AgentId, ["content"] = entry.Payload,
                        ["raw_zstd"] = entry.VisibleDialogue ? compressor.Wrap(TranscriptJson.WithoutThinking(row, utf8)).ToArray() : null,
                        ["src"] = $"{path}:{lineNumber}",
                    }, eventAtUtcMs: entry.CreatedAt);
                }
                else duplicateEvent = true;
            }
            if (!duplicateEvent) recordsWritten++;
            if (!duplicateEvent && record.Usage is { } usage)
            {
                if (!totals.TryGetValue(session, out var responses))
                    totals[session] = responses = round.GetProgress("usage:" + session) is { } saved
                        ? JsonSerializer.Deserialize(saved, ClaudeJson.Default.DictionaryStringUsageProgress)! : [];
                var counts = usage.Totals;
                if (responses.TryGetValue(usage.ResponseId, out var progress))
                {
                    if (progress.Latest == counts || progress.Seen.Contains(counts)) return;
                    progress.Seen.Add(counts);
                    responses[usage.ResponseId] = progress with { Latest = counts };
                }
                else
                {
                    responses[usage.ResponseId] = new(counts, [counts]);
                }
                round.WriteEvent("usage", at, new Dictionary<string, object?>
                {
                    ["session"] = session, ["response_id"] = usage.ResponseId, ["recorded_at"] = usage.RecordedAt,
                    ["model"] = counts.Model, ["input_tokens"] = counts.Input, ["cache_read_tokens"] = counts.Cached,
                    ["cache_write_tokens"] = counts.CacheWrite, ["output_tokens"] = counts.Output, ["reasoning_tokens"] = counts.Reasoning,
                }, eventAtUtcMs: usage.RecordedAt);
            }
        });
        foreach (var (session, seen) in ids)
            round.SetProgress("uuids:" + session, JsonSerializer.Serialize(seen, ClaudeJson.Default.HashSetString));
        foreach (var (session, responses) in totals)
            round.SetProgress("usage:" + session, JsonSerializer.Serialize(responses, ClaudeJson.Default.DictionaryStringUsageProgress));
        bytesRead = reader.BytesRead;
        recordsRead = reader.RecordsRead;
        return recordsWritten;
    }

    private static ParsedRecord? ReadRecord(JsonElement row, (string? SessionId, string? AgentId) agentSource)
    {
        var kind = ReadString(row, "type");
        var sessionId = ReadString(row, "sessionId");
        if (string.IsNullOrEmpty(sessionId) || kind is "queue-operation" or "agent-name" or "permission-mode" ||
            kind?.StartsWith("file-history-", StringComparison.Ordinal) == true ||
            kind?.StartsWith("api-request", StringComparison.Ordinal) == true)
            return null;

        var parentSession = ReadString(row, "parentSessionId") ?? agentSource.SessionId;
        if (parentSession == sessionId) parentSession = null;
        if (kind is "custom-title" or "ai-title")
        {
            var value = ReadString(row, kind == "custom-title" ? "customTitle" : "aiTitle");
            return value is null ? null : new(sessionId, parentSession, Title: new(kind == "custom-title" ? "custom_title" : "ai_title", value));
        }

        long? createdAt = DateTimeOffset.TryParse(ReadString(row, "timestamp"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp.ToUnixTimeMilliseconds() : null;
        var message = ReadValue(row, "message");
        var usage = kind == "assistant" ? ReadUsage(message, createdAt) : null;
        var uuid = ReadString(row, "uuid");
        if (string.IsNullOrEmpty(uuid))
            return usage is null ? null : new(sessionId, parentSession, Usage: usage);

        var content = ReadValue(message, "content");
        JsonElement firstBlock = default, primaryBlock = default;
        var hasVisibleBlock = content.ValueKind == JsonValueKind.String;
        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (firstBlock.ValueKind == JsonValueKind.Undefined) firstBlock = item;
                var itemType = ReadString(item, "type");
                if (primaryBlock.ValueKind == JsonValueKind.Undefined && itemType is not ("thinking" or "redacted_thinking" or "signature"))
                    primaryBlock = item;
                if (itemType is "text" or "image" or "document") hasVisibleBlock = true;
            }
            if (primaryBlock.ValueKind == JsonValueKind.Undefined) primaryBlock = firstBlock;
        }
        var block = primaryBlock;
        var blockType = kind switch
        {
            "attachment" => ReadString(ReadValue(row, "attachment"), "type"),
            "system" => ReadString(row, "subtype"),
            "user" or "assistant" => content.ValueKind == JsonValueKind.String ? "text" : ReadString(block, "type"),
            _ => ReadString(block, "type"),
        };
        var visible = !IsTrue(row, "isMeta") && (kind == "assistant" ||
            kind == "user" && !IsTrue(row, "isCompactSummary") && ReadString(ReadValue(row, "origin"), "kind") is null or "human");
        var humanPrompt = kind == "user" && visible && blockType is "text" or "image" or "document";
        var text = content.ValueKind == JsonValueKind.String ? content.GetString() : ReadString(block, "text");
        var slashCommand = text?.StartsWith("<command-name>", StringComparison.Ordinal) == true ||
            text?.StartsWith("<local-command-", StringComparison.Ordinal) == true;

        var toolUseId = (kind, blockType) switch
        {
            ("assistant", "tool_use") => ReadString(block, "id"),
            ("user", "tool_result") => ReadString(block, "tool_use_id"),
            _ => null,
        };
        var payload = (kind, blockType) switch
        {
            ("assistant", "tool_use") => Pick(block, "name", "input"),
            ("user", "tool_result") => ToolResult(block, ReadValue(row, "permissionDecision")),
            (_, "text") when visible && text is not null => Payload(writer => writer.WriteString("text", text)),
            (_, "image") when visible => Pick(block, "source"),
            (_, "document") when visible => Pick(block, "source", "title", "context", "citations"),
            _ => null,
        };
        var parentUuid = ReadValue(row, "parentUuid").ValueKind == JsonValueKind.Null ? "" : ReadString(row, "parentUuid");
        var entry = new TranscriptEvent(uuid, parentUuid, kind, blockType, createdAt, ReadString(row, "cwd"),
            ReadString(row, "gitBranch"), ReadString(row, "entrypoint"), kind == "assistant" ? ReadString(message, "id") : null,
            humanPrompt && !slashCommand ? ReadString(row, "promptSource") : null,
            humanPrompt ? ReadString(row, "permissionMode") : null, toolUseId,
            IsTrue(row, "isSidechain") || agentSource.AgentId is not null, ReadString(row, "agentId") ?? agentSource.AgentId, payload,
            // A tool event keeps only its metadata, even when the row also carries visible text.
            visible && hasVisibleBlock && blockType is not ("tool_use" or "tool_result"));
        return new(sessionId, parentSession, Event: entry, Usage: usage);
    }

    private static string Payload(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, TranscriptJson.Options))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static string Pick(JsonElement value, params string[] keys) => Payload(writer =>
    {
        foreach (var key in keys)
            if (value.TryGetProperty(key, out var field))
            {
                writer.WritePropertyName(key);
                field.WriteTo(writer);
            }
    });

    private static string ToolResult(JsonElement block, JsonElement permission) => Payload(writer =>
    {
        var isError = ReadValue(block, "is_error").ValueKind switch
        {
            JsonValueKind.True => (bool?)true,
            JsonValueKind.False => false,
            _ => null,
        };
        var content = ReadValue(block, "content");
        var text = content.ValueKind == JsonValueKind.String ? content.GetString() : null;
        if (isError is bool error) writer.WriteBoolean("is_error", error);
        else writer.WriteNull("is_error");
        writer.WriteString("permission_decision", ReadString(permission, "decision"));
        writer.WriteString("permission_source", ReadString(permission, "source"));
        if (content.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) writer.WriteNull("content_length");
        else writer.WriteNumber("content_length", text?.Length ?? content.GetRawText().Length);
        if (isError == true)
        {
            if (content.ValueKind == JsonValueKind.Array)
                text = string.Join('\n', content.EnumerateArray().Where(part => ReadString(part, "type") == "text")
                    .Select(part => ReadString(part, "text")));
            if (text is not null) writer.WriteString("error_text", text);
        }
    });

    private static Usage? ReadUsage(JsonElement message, long? recordedAt)
    {
        var responseId = ReadString(message, "id");
        var model = ReadString(message, "model");
        var counts = ReadValue(message, "usage");
        if (string.IsNullOrEmpty(responseId) || model == "<synthetic>" ||
            ReadCount(counts, "input_tokens") is not long uncached ||
            ReadCount(counts, "output_tokens") is not long output)
            return null;

        var cached = ReadCount(counts, "cache_read_input_tokens") ?? 0;
        var cacheWrite = ReadCount(counts, "cache_creation_input_tokens") ?? 0;
        var reasoning = counts.TryGetProperty("output_tokens_details", out var details)
            ? ReadCount(details, "thinking_tokens") : null;
        return new Usage(responseId, recordedAt, new(string.IsNullOrEmpty(model) ? null : model, uncached + cached + cacheWrite, cached, cacheWrite, output, reasoning));
    }

    private static long? ReadCount(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var count) ? count : null;

    private static string? ReadString(JsonElement value, string key)
    {
        var field = ReadValue(value, key);
        return field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    }

    private static JsonElement ReadValue(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) ? field : default;

    private static bool IsTrue(JsonElement value, string key) => ReadValue(value, key).ValueKind == JsonValueKind.True;

    private sealed record ParsedRecord(string SessionId, string? ParentSessionId, Title? Title = null,
        TranscriptEvent? Event = null, Usage? Usage = null);
    private sealed record Title(string Kind, string Value);
    private sealed record TranscriptEvent(string Uuid, string? ParentUuid, string? RowType, string? BlockType, long? CreatedAt,
        string? Cwd, string? GitBranch, string? Entrypoint, string? ResponseId, string? PromptSource, string? PermissionMode,
        string? ToolUseId, bool IsSidechain, string? AgentId, string? Payload, bool VisibleDialogue);
    private sealed record Usage(string ResponseId, long? RecordedAt, UsageTotals Totals);
}

internal sealed record UsageTotals(string? Model, long Input, long Cached, long CacheWrite, long Output, long? Reasoning);
internal sealed record UsageProgress(UsageTotals Latest, List<UsageTotals> Seen);
