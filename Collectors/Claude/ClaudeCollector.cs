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
        reader.Read(projects, changedPaths, (path, sourceId, lineNumber, row, utf8, drift, acceptLine) =>
        {
            var record = ReadRecord(row, TranscriptReader.AgentSource(projects, path), drift);
            if (record is null || !acceptLine()) return;
            var session = record.SessionId;
            var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Resumed and forked transcripts copy earlier rows; those describe nothing new.
            var duplicateEvent = false;
            if (record.Event is { } observed)
            {
                if (!ids.TryGetValue(session, out var seen))
                    ids[session] = seen = round.GetProgress("uuids:" + session) is { } saved
                        ? JsonSerializer.Deserialize(saved, ClaudeJson.Default.HashSetString)! : [];
                duplicateEvent = !seen.Add(observed.Uuid);
            }
            var previous = round.GetState("session", session)?.Values;
            var patch = new Dictionary<string, object?>();
            var parent = previous?.GetValueOrDefault("parent_session") as string;
            if (parent == null || parent.Length == 0 && record.ParentSessionId != null)
                patch["parent_session"] = record.ParentSessionId ?? "";
            if (record.Title is { } title && !Equals(title.Value, previous?.GetValueOrDefault(title.Kind)))
                patch[title.Kind] = title.Value;
            if (record.DerivedFrom is { } derived && !Equals(derived, previous?.GetValueOrDefault("derived_from")))
                patch["derived_from"] = derived;
            // Subagent files are read separately from the main transcript and would interleave older versions.
            if (!duplicateEvent && record.Event is { IsSidechain: false, Version: { } version } &&
                !Equals(version, previous?.GetValueOrDefault("client_version")))
                patch["client_version"] = version;
            if (patch.Count > 0)
                round.WriteState("session", session, "set", at, "replay", patch, eventAtUtcMs: record.Event?.CreatedAt);

            if (record.PullRequest is { } pull && round.GetState("pull_request", $"{session}/{pull.Url}") is null)
                round.WriteState("pull_request", $"{session}/{pull.Url}", "set", at, "replay", new Dictionary<string, object?>
                {
                    ["session"] = session, ["url"] = pull.Url, ["repository"] = pull.Repository,
                    ["number"] = pull.Number, ["linked_at"] = pull.LinkedAt,
                }, eventAtUtcMs: pull.LinkedAt);

            if (!duplicateEvent && record.Event is { } entry)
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

    private static ParsedRecord? ReadRecord(JsonElement row, (string? SessionId, string? AgentId) agentSource, DriftProbe drift)
    {
        var kind = ReadString(row, "type");
        var variant = drift.Variant("type", kind, row);
        if (variant?.IsIgnored == true) return null;
        var sessionId = ReadString(row, "sessionId");
        if (variant != null && string.IsNullOrEmpty(sessionId) && ReadValue(row, "sessionId").ValueKind != JsonValueKind.Null)
            drift.Broken($"{kind}.sessionId", row);

        var parentSession = ReadString(row, "parentSessionId") ?? agentSource.SessionId;
        if (parentSession == sessionId) parentSession = null;
        if (kind is "custom-title" or "ai-title")
        {
            var field = kind == "custom-title" ? "customTitle" : "aiTitle";
            var value = ReadString(row, field);
            if (value == null && ReadValue(row, field).ValueKind != JsonValueKind.Null) drift.Broken($"{kind}.{field}", row);
            return value is null || string.IsNullOrEmpty(sessionId) ? null :
                new(sessionId, parentSession, Title: new(kind == "custom-title" ? "custom_title" : "ai_title", value));
        }

        if (kind == "derived-from")
        {
            var sessions = ReadValue(row, "sessions");
            if (sessions.ValueKind != JsonValueKind.Array)
            {
                if (sessions.ValueKind != JsonValueKind.Null) drift.Broken("derived-from.sessions", row);
                return null;
            }
            return !string.IsNullOrEmpty(sessionId) && DerivedFrom(sessions, sessionId) is { } ancestors
                ? new(sessionId, parentSession, DerivedFrom: ancestors) : null;
        }

        long? createdAt = DateTimeOffset.TryParse(ReadString(row, "timestamp"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp.ToUnixTimeMilliseconds() : null;
        if (kind == "pr-link")
        {
            var url = ReadString(row, "prUrl");
            if (string.IsNullOrEmpty(url) && ReadValue(row, "prUrl").ValueKind != JsonValueKind.Null) drift.Broken("pr-link.prUrl", row);
            return string.IsNullOrEmpty(url) || string.IsNullOrEmpty(sessionId) ? null : new(sessionId, parentSession,
                PullRequest: new(url, ReadString(row, "prRepository"), ReadCount(row, "prNumber"), createdAt));
        }
        var message = ReadValue(row, "message");
        var usage = kind == "assistant" ? ReadUsage(message, createdAt, drift) : null;
        var uuid = ReadString(row, "uuid");
        var uuidKind = ReadValue(row, "uuid").ValueKind;
        if (variant != null && string.IsNullOrEmpty(uuid) && uuidKind != JsonValueKind.Null &&
            !(uuidKind == JsonValueKind.Undefined && usage != null)) drift.Broken($"{kind}.uuid", row);

        var content = ReadValue(message, "content");
        var origin = ReadValue(row, "origin");
        var originKind = ReadString(origin, "kind");
        if (ReadValue(origin, "kind").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            drift.Variant("origin.kind", originKind, origin, key: "kind");
        if (kind is "user" or "assistant")
        {
            drift.Fields($"{kind}.message", message);
            if (kind == "user") drift.Fields("user.permissionDecision", ReadValue(row, "permissionDecision"));
        }
        string? firstType = null, primaryType = null;
        var text = MessageParts.String(message, "content");
        var tools = new List<ToolBlock>();
        var hasVisibleBlock = content.ValueKind == JsonValueKind.String;
        if (content.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in content.EnumerateArray())
            {
                var itemType = ReadString(item, "type");
                firstType ??= itemType;
                if (itemType is not ("thinking" or "redacted_thinking" or "signature")) primaryType ??= itemType;
                if (kind is "user" or "assistant")
                {
                    drift.Variant("message.content.type", itemType, item);
                    if (itemType is "text" or "image" or "document") hasVisibleBlock = true;
                    if (itemType == "text" && string.IsNullOrWhiteSpace(text)) text = MessageParts.String(item, "text");
                    if (itemType is "tool_use" or "tool_result")
                        tools.Add(new(index, itemType, ReadString(item, itemType == "tool_use" ? "id" : "tool_use_id"), item));
                }
                index++;
            }
        }
        var blockType = kind switch
        {
            "attachment" => ReadString(ReadValue(row, "attachment"), "type"),
            "system" => ReadString(row, "subtype"),
            "user" or "assistant" when content.ValueKind == JsonValueKind.String => "text",
            _ => primaryType ?? firstType,
        };
        if (kind == "system") drift.Variant("system.subtype", blockType, row, key: "subtype");
        if (kind == "attachment") drift.Variant("attachment.type", blockType, ReadValue(row, "attachment"));
        if (string.IsNullOrEmpty(sessionId)) return null;
        if (string.IsNullOrEmpty(uuid))
            return usage is null ? null : new(sessionId, parentSession, Usage: usage);
        var visible = !IsTrue(row, "isMeta") && (kind == "assistant" ||
            kind == "user" && !IsTrue(row, "isCompactSummary") && originKind is null or "human");
        var dialogue = visible && hasVisibleBlock;
        var hasToolResult = tools.Any(t => t.Type == "tool_result");
        var humanPrompt = kind == "user" && dialogue && !hasToolResult;
        var slashCommand = text?.StartsWith("<command-name>", StringComparison.Ordinal) == true ||
            text?.StartsWith("<local-command-", StringComparison.Ordinal) == true;

        var apiError = kind == "assistant" && ReadValue(row, "apiError").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            ? drift.Variant("assistant.apiError", ReadString(row, "apiError"), row, checkFields: false, key: "apiError") : null;
        // Another session supplied this prompt through the host app, or a program started inside the app sent it:
        // such a program inherits the app's entrypoint, so its sdk prompts look like ones typed there.
        var notTyped = kind == "user" && (IsTrue(row, "hostSaysNotTyped") ||
            IsTrue(row, "entrypointInherited") && ReadString(row, "promptSource") == "sdk");
        string? payload = null;
        if (dialogue || tools.Count > 0)
            payload = Payload(writer =>
            {
                if (dialogue)
                {
                    WriteParts(writer, message);
                    if (ReadString(row, "interruptedMessageId") is { } interrupted) writer.WriteString("interrupted_message_id", interrupted);
                    if (IsTrue(row, "interruptedByCancel")) writer.WriteBoolean("interrupted_by_cancel", true);
                    if (apiError?.IsIgnored == false) writer.WriteString("api_error", apiError.Value);
                    if (notTyped) writer.WriteBoolean("not_typed", true);
                }
                if (tools.Count > 0) WriteTools(writer, tools, row);
            });
        else if (kind == "user" && blockType == "text" && ReadString(row, "usageLimitNote") is { } note)
            payload = Payload(writer => writer.WriteString("usage_limit_note", note));
        var parentUuid = ReadValue(row, "parentUuid").ValueKind == JsonValueKind.Null ? "" : ReadString(row, "parentUuid");
        var entry = new TranscriptEvent(uuid, parentUuid, kind, blockType, createdAt, ReadString(row, "cwd"),
            ReadString(row, "gitBranch"), ReadString(row, "entrypoint"), kind == "assistant" ? ReadString(message, "id") : null,
            humanPrompt && !slashCommand ? ReadString(row, "promptSource") : null,
            humanPrompt ? ReadString(row, "permissionMode") : null, tools.FirstOrDefault()?.Id,
            IsTrue(row, "isSidechain") || agentSource.AgentId is not null, ReadString(row, "agentId") ?? agentSource.AgentId, payload,
            dialogue && !hasToolResult, ReadString(row, "version"));
        return new(sessionId, parentSession, Event: entry, Usage: usage);
    }

    // The source repeats every ancestor each time, and lists the session itself after a compaction.
    private static string? DerivedFrom(JsonElement sessions, string sessionId)
    {
        using var stream = new MemoryStream();
        var count = 0;
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var session in sessions.EnumerateArray())
            {
                if (ReadString(session, "id") is not { Length: > 0 } id || id == sessionId) continue;
                writer.WriteStartObject();
                writer.WriteString("id", id);
                writer.WriteString("via", ReadString(session, "via"));
                writer.WriteEndObject();
                count++;
            }
            writer.WriteEndArray();
        }
        return count == 0 ? null : Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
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

    // Exclude thinking, tools and unknown blocks. Embedded media and signed URLs stay in the original record.
    private static void WriteParts(Utf8JsonWriter writer, JsonElement message)
    {
        var content = message.GetProperty("content");
        writer.WriteStartArray("parts");
        if (content.ValueKind == JsonValueKind.String)
            MessageParts.Write(writer, "text", MessageParts.String(message, "content"));
        else
            foreach (var item in content.EnumerateArray())
            {
                var type = MessageParts.String(item, "type");
                if (type == "text") MessageParts.Write(writer, type, MessageParts.String(item, "text"));
                else if (type is "image" or "document")
                {
                    var reference = MessageParts.String(ReadValue(item, "source"), "file_id");
                    if (type == "image") MessageParts.Write(writer, type, reference: reference);
                    else
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type", type);
                        if (reference != null) writer.WriteString("ref", reference);
                        Copy(writer, item, "title", "context", "citations");
                        writer.WriteEndObject();
                    }
                }
            }
        writer.WriteEndArray();
    }

    private sealed record ToolBlock(int Index, string Type, string? Id, JsonElement Block);

    private static void WriteTools(Utf8JsonWriter writer, List<ToolBlock> tools, JsonElement row)
    {
        writer.WriteStartArray("tools");
        foreach (var tool in tools)
        {
            writer.WriteStartObject();
            writer.WriteString("type", tool.Type);
            writer.WriteNumber("index", tool.Index);
            writer.WriteString("id", tool.Id);
            if (tool.Type == "tool_use") Copy(writer, tool.Block, "name", "input");
            else WriteResult(writer, tool.Block, ReadValue(row, "permissionDecision"), ReadString(row, "toolDenialKind"));
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void Copy(Utf8JsonWriter writer, JsonElement value, params string[] keys)
    {
        foreach (var key in keys)
            if (value.TryGetProperty(key, out var field))
            {
                writer.WritePropertyName(key);
                field.WriteTo(writer);
            }
    }

    private static void WriteResult(Utf8JsonWriter writer, JsonElement block, JsonElement permission, string? denial)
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
        if (denial is not null) writer.WriteString("denial_kind", denial);
        if (content.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) writer.WriteNull("content_length");
        else writer.WriteNumber("content_length", text?.Length ?? content.GetRawText().Length);
        if (isError == true)
        {
            if (content.ValueKind == JsonValueKind.Array)
                text = string.Join('\n', content.EnumerateArray().Where(part => ReadString(part, "type") == "text")
                    .Select(part => ReadString(part, "text")));
            if (text is not null) writer.WriteString("error_text", text);
        }
    }

    private static Usage? ReadUsage(JsonElement message, long? recordedAt, DriftProbe drift)
    {
        var responseId = ReadString(message, "id");
        var model = ReadString(message, "model");
        var counts = ReadValue(message, "usage");
        if (counts.ValueKind != JsonValueKind.Object || model == "<synthetic>") return null;
        drift.Fields("assistant.message.usage", counts);
        var details = ReadValue(counts, "output_tokens_details");
        drift.Fields("assistant.message.usage.output_tokens_details", details);
        var input = ReadCount(counts, "input_tokens");
        var output = ReadCount(counts, "output_tokens");
        if (input == null && ReadValue(counts, "input_tokens").ValueKind != JsonValueKind.Null)
            drift.Broken("assistant.message.usage.input_tokens", counts);
        if (output == null && ReadValue(counts, "output_tokens").ValueKind != JsonValueKind.Null)
            drift.Broken("assistant.message.usage.output_tokens", counts);
        if (string.IsNullOrEmpty(responseId) && ReadValue(message, "id").ValueKind != JsonValueKind.Null)
            drift.Broken("assistant.message.id", message);
        if (string.IsNullOrEmpty(responseId) || input == null || output == null) return null;

        var cached = ReadCount(counts, "cache_read_input_tokens") ?? 0;
        var cacheWrite = ReadCount(counts, "cache_creation_input_tokens") ?? 0;
        var reasoning = ReadCount(details, "thinking_tokens");
        return new Usage(responseId, recordedAt, new(string.IsNullOrEmpty(model) ? null : model, input.Value + cached + cacheWrite, cached, cacheWrite, output.Value, reasoning));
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
        string? DerivedFrom = null, PullRequest? PullRequest = null, TranscriptEvent? Event = null, Usage? Usage = null);
    private sealed record PullRequest(string Url, string? Repository, long? Number, long? LinkedAt);
    private sealed record Title(string Kind, string Value);
    private sealed record TranscriptEvent(string Uuid, string? ParentUuid, string? RowType, string? BlockType, long? CreatedAt,
        string? Cwd, string? GitBranch, string? Entrypoint, string? ResponseId, string? PromptSource, string? PermissionMode,
        string? ToolUseId, bool IsSidechain, string? AgentId, string? Payload, bool VisibleDialogue, string? Version);
    private sealed record Usage(string ResponseId, long? RecordedAt, UsageTotals Totals);
}

internal sealed record UsageTotals(string? Model, long Input, long Cached, long CacheWrite, long Output, long? Reasoning);
internal sealed record UsageProgress(UsageTotals Latest, List<UsageTotals> Seen);
