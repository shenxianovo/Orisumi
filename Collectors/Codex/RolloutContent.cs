using System.Text;
using System.Text.Json;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Collectors.Codex;

public static partial class CodexCollector
{
    private static string? ItemType(JsonElement item, string? kind, DriftProbe drift)
    {
        if (kind is null or "token_usage_record") return null;
        var type = String(item, "type");
        if (kind == "realtime_item") return type;
        // Legacy response items use the payload itself. Extension fields belong to the more specific kind.
        if (kind != "web_search_call" && (kind == "item_completed" || type != null))
            drift.Variant("item_type", type, item, checkFields: type != "Extension");
        if (type == "Extension")
        {
            var extension = String(item, "kind");
            drift.Variant("Extension.kind", extension, item, key: "kind");
            type = extension switch
            {
                "web.search" => "WebSearch",
                "clock.sleep" => "Sleep",
                "image_gen.generation" => "ImageGeneration",
                _ => "Extension",
            };
        }
        if (type == "web_search_call") type = "WebSearch";
        if (type == "WebSearch") drift.Fields("WebSearch.action", Field(item, "action"));
        return type;
    }

    private static string? EventContent(string kind, JsonElement payload, JsonElement item, string? itemType, DriftProbe drift)
    {
        var fields = kind == "turn_context" ? ["model", "cwd", "approval_policy", "sandbox_policy"]
            : kind == "turn_aborted" ? ["reason"]
            : itemType switch
            {
                "realtime_session_started" => ["realtime_session_id"],
                "transcript_segment" => ["realtime_session_id", "role", "text"],
                "realtime_session_closed" => ["realtime_session_id", "outcome"],
                "UserMessage" or "AgentMessage" => [],
                "CommandExecution" => ["command", "cwd", "exit_code", "duration"],
                "FileChange" => [],
                "McpToolCall" => ["server", "tool", "arguments", "status"],
                "WebSearch" or "Sleep" => [],
                "ImageGeneration" => ["prompt", "status"],
                _ => (string[]?)null,
            };
        if (fields is null) return null;

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            Copy(writer, kind is "turn_context" or "turn_aborted" ? payload : item, fields);
            if (itemType is "UserMessage" or "AgentMessage") WriteParts(writer, item, drift);
            if (itemType == "WebSearch")
            {
                var action = Field(item, "action");
                var query = String(item, "query") ?? String(action, "query");
                if (query is not null) writer.WriteString("query", query);
                Copy(writer, action, ["queries"]);
                var status = String(item, "status") ?? (kind == "item_completed" ? "completed" : null);
                if (status is not null) writer.WriteString("status", status);
            }
            if (itemType == "Sleep" && Integer(item, "durationMs") is long duration)
                writer.WriteNumber("duration_ms", duration);
            if (itemType == "ImageGeneration" && String(item, "revisedPrompt") is { } revisedPrompt)
                writer.WriteString("revised_prompt", revisedPrompt);
            if (itemType == "CommandExecution" && String(item, "aggregated_output") is { } output)
            {
                writer.WriteNumber("output_length", output.Length);
                if (Integer(item, "exit_code") is long code && code != 0)
                    writer.WriteString("aggregated_output", output);
            }
            if (itemType == "FileChange" && Field(item, "changes") is { ValueKind: JsonValueKind.Object } changes)
            {
                writer.WriteStartObject("changes");
                foreach (var change in changes.EnumerateObject())
                {
                    writer.WriteStartObject(change.Name);
                    Copy(writer, change.Value, ["type", "move_path"]);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return stream.Length == 2 ? null : Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static void WriteParts(Utf8JsonWriter writer, JsonElement item, DriftProbe drift)
    {
        writer.WriteStartArray("parts");
        var content = Field(item, "content");
        if (content.ValueKind == JsonValueKind.String)
            MessageParts.Write(writer, "text", MessageParts.String(item, "content"));
        else if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                var type = MessageParts.String(block, "type");
                drift.Variant("item.content.type", type, block);
                switch (type)
                {
                    case "text" or "Text":
                        var textField = Field(block, "text");
                        var text = MessageParts.String(block, "text");
                        if (text is null && textField.ValueKind != JsonValueKind.Null) drift.Broken("item.content.text", block);
                        MessageParts.Write(writer, "text", text);
                        break;
                    case "local_image":
                        MessageParts.Write(writer, "image", reference: LocalPath(MessageParts.String(block, "path")));
                        break;
                    case "image":
                        MessageParts.Write(writer, "image");
                        break;
                    case "document":
                        var reference = SafeId(MessageParts.String(block, "file_id") ?? MessageParts.String(Field(block, "source"), "file_id") ??
                            MessageParts.String(block, "ref")) ?? LocalPath(MessageParts.String(block, "path"));
                        MessageParts.Write(writer, "document", reference: reference);
                        break;
                }
            }
        }
        else if (content.ValueKind != JsonValueKind.Null) drift.Broken("item.content", item);
        writer.WriteEndArray();

        // Keep local paths and safe file IDs; URLs, data URIs and raw base64 payloads belong in raw_zstd.
        static string? LocalPath(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Contains("://", StringComparison.Ordinal) ||
                value.StartsWith("//", StringComparison.Ordinal) || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                value.Any(char.IsControl))
                return null;
            var drive = value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '/' or '\\';
            if (value.Contains(':') && !drive) return null;
            return value.StartsWith('/') || drive || value.Contains('/') || value.Contains('\\') ? value : SafeId(value);
        }

        static string? SafeId(string? value) => value is { Length: > 0 and <= 256 } &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ? value : null;
    }

    private static void Copy(Utf8JsonWriter writer, JsonElement source, string[] fields)
    {
        foreach (var name in fields)
        {
            var field = Field(source, name);
            if (field.ValueKind == JsonValueKind.Undefined) continue;
            writer.WritePropertyName(name);
            field.WriteTo(writer);
        }
    }
}
