using System.Text;
using System.Text.Json;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using ZstdSharp;

namespace Orisumi.Collectors.Codex;

internal sealed partial class ChatGptReader
{
    private static void Detail(SegmentRound round, DriftProbe probe, Compressor compressor, long now,
        string id, JsonElement root)
    {
        probe.Fields("conversation", root);
        var values = Summary(root);
        var updated = values["updated_at"] as long?;
        var prior = round.GetState("conversation", id)?.Values;
        var priorTail = prior?.GetValueOrDefault("current_message") as string;
        var current = Text(root, "current_node");
        var page = Field(root, "page_info");
        var messages = Field(root, "messages");
        var mapping = Field(root, "mapping");
        var tree = mapping.ValueKind == JsonValueKind.Object;
        var parents = new Dictionary<string, string?>();
        var visible = new Dictionary<string, JsonElement>();
        string? tail = null;
        if (tree)
        {
            foreach (var node in mapping.EnumerateObject())
            {
                parents[node.Name] = Field(node.Value, "parent").ValueKind == JsonValueKind.Null ? "" : Text(node.Value, "parent");
                var message = Field(node.Value, "message");
                if (message.ValueKind != JsonValueKind.Object || !Dialogue(message, probe)) continue;
                if (Text(message, "id") != node.Name) { probe.Broken("mapping.id", message); continue; }
                visible[node.Name] = message;
            }
            tail = Nearest(current);
        }
        else if (messages.ValueKind == JsonValueKind.Array)
        {
            foreach (var message in messages.EnumerateArray())
            {
                if (Text(message, "id") is not { Length: > 0 } key) { probe.Broken("message.id", message); continue; }
                parents[key] = Text(Field(message, "metadata"), "parent_id");
                if (Dialogue(message, probe)) visible[key] = message;
            }
        }
        else { probe.Broken("conversation.messages", root); return; }

        // Without a revision clock, accept an extension only when it connects to the known path.
        var older = prior?.GetValueOrDefault("detail_at") is long last &&
            (updated is long time ? time < last : priorTail != null && !parents.ContainsKey(priorTail) && !parents.ContainsValue(priorTail));
        // A page is ordered even when parent_id is absent or points into omitted tool and reasoning nodes.
        // Its first visible message may already have a predecessor from a longer page or tree.
        foreach (var (key, message) in visible)
        {
            var previous = tree ? Nearest(parents[key]) : tail;
            if (!tree)
            {
                if (previous == null && parents[key] is { Length: > 0 } parent) previous = Nearest(parent);
                tail = key;
            }
            var fields = Message(message, probe, compressor);
            fields["conversation"] = id;
            fields["parent_id"] = parents[key];
            fields["previous_message"] = previous;
            Patch(round, "message", id + "/" + key, now, fields, older);
        }
        if (!older)
        {
            values["has_previous_page"] = Flag(page, "has_previous_page");
            values["has_next_page"] = Flag(page, "has_next_page");
            // When only a middle page survives, make it readable without assigning it a head revision.
            if (priorTail == null && Flag(page, "has_next_page") == 1) values["current_message"] = tail;
            if (Flag(page, "has_next_page") != 1 && !string.IsNullOrEmpty(tail))
            {
                values["detail_at"] = updated;
                values["current_node"] = current;
                values["current_message"] = tail;
            }
        }
        Patch(round, "conversation", id, now, values, older);

        string? Nearest(string? node)
        {
            for (var remaining = parents.Count; !string.IsNullOrEmpty(node) && remaining > 0; remaining--)
            {
                if (visible.ContainsKey(node) || !parents.ContainsKey(node) && round.GetProgress("message:" + id + "/" + node) != null) return node;
                node = parents.GetValueOrDefault(node);
            }
            return string.IsNullOrEmpty(node) ? node : null;
        }
    }

    private static bool Dialogue(JsonElement message, DriftProbe probe)
    {
        probe.Fields("message", message);
        var author = Field(message, "author");
        var role = Text(author, "role");
        if (probe.Variant("author.role", role, author, key: "role") is not { IsIgnored: false } ||
            Text(message, "recipient") != "all" || Flag(Field(message, "metadata"), "is_visually_hidden_from_conversation") == 1 ||
            role == "assistant" && Text(message, "channel") is not (null or "final" or "commentary")) return false;
        var content = Field(message, "content");
        if (probe.Variant("content.content_type", Text(content, "content_type"), content, key: "content_type") is not { IsIgnored: false }) return false;
        if (Field(content, "parts").ValueKind == JsonValueKind.Array) return true;
        probe.Broken("content.parts", content);
        return false;
    }

    private static Dictionary<string, object?> Message(JsonElement message, DriftProbe probe, Compressor compressor)
    {
        var metadata = Field(message, "metadata");
        var role = Text(Field(message, "author"), "role");
        var content = Field(message, "content");
        using var body = new MemoryStream();
        using var raw = new MemoryStream();
        using (var writer = new Utf8JsonWriter(body, TranscriptJson.Options))
        using (var source = new Utf8JsonWriter(raw, TranscriptJson.Options))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("parts");
            // Rebuild only the source fields needed for replay. Metadata also contains tool payloads and signed URLs.
            source.WriteStartObject();
            Copy(source, message, "id", "create_time", "update_time", "status", "end_turn", "recipient", "channel");
            source.WriteStartObject("author");
            source.WriteString("role", role);
            source.WriteEndObject();
            source.WriteStartObject("content");
            source.WriteString("content_type", Text(content, "content_type"));
            source.WriteStartArray("parts");
            var media = new HashSet<string>();
            foreach (var part in Field(content, "parts").EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                {
                    string? text;
                    try { text = part.GetString(); }
                    catch (InvalidOperationException) { probe.Broken("part.text"); continue; }
                    MessageParts.Write(writer, "text", text);
                    source.WriteStringValue(text);
                    continue;
                }
                if (part.ValueKind == JsonValueKind.Null) continue;
                var type = Text(part, "content_type");
                if (probe.Variant("part.content_type", type, part, key: "content_type") is not { IsIgnored: false }) continue;
                source.WriteStartObject();
                source.WriteString("content_type", type);
                if (type == "audio_transcription")
                {
                    var text = Text(part, "text");
                    MessageParts.Write(writer, "audio_transcript", text);
                    source.WriteString("text", text);
                }
                else if (type == "image_asset_pointer")
                {
                    var pointer = Text(part, "asset_pointer");
                    if (pointer != null && (pointer.StartsWith("sediment://", StringComparison.Ordinal) ||
                        pointer.StartsWith("file-service://", StringComparison.Ordinal)) && SafeId(pointer[(pointer.IndexOf("://", StringComparison.Ordinal) + 3)..]) is { } fileId)
                    {
                        media.Add(fileId);
                        source.WriteString("asset_pointer", pointer);
                    }
                    else pointer = null;
                    MessageParts.Write(writer, "image", reference: pointer);
                    Copy(source, part, "height", "width", "size_bytes");
                }
                source.WriteEndObject();
            }
            source.WriteEndArray();
            source.WriteEndObject();
            source.WriteStartObject("metadata");
            Copy(source, metadata, "parent_id", "turn_id", "turn_exchange_id", "working_turn_id", "model_slug",
                "async_source", "automation_id", "has_versions", "is_merged_message", "continuation_message_id", "voice_session_id");
            if (Field(metadata, "source_message_ids") is { ValueKind: JsonValueKind.Array } ids)
            {
                source.WriteStartArray("source_message_ids");
                foreach (var value in ids.EnumerateArray())
                    if (value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var guid)) source.WriteStringValue(guid);
                source.WriteEndArray();
            }
            if (Field(metadata, "attachments") is { ValueKind: JsonValueKind.Array } attachments)
            {
                source.WriteStartArray("attachments");
                foreach (var attachment in attachments.EnumerateArray())
                {
                    if (SafeId(Text(attachment, "id")) is not { } fileId) continue;
                    source.WriteStartObject();
                    Copy(source, attachment, "id", "mime_type", "name", "size", "height", "width");
                    source.WriteEndObject();
                    if (media.Add(fileId))
                        MessageParts.Write(writer, Text(attachment, "mime_type")?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
                            ? "image" : "document", reference: fileId);
                }
                source.WriteEndArray();
            }
            source.WriteEndObject();
            source.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return new()
        {
            ["role"] = role, ["channel"] = Text(message, "channel") ?? "", ["recipient"] = Text(message, "recipient"),
            ["status"] = Text(message, "status"), ["created_at"] = Time(message, "create_time"), ["updated_at"] = Time(message, "update_time"),
            ["turn_id"] = Text(metadata, "turn_id"), ["turn_exchange_id"] = Text(metadata, "turn_exchange_id"),
            ["working_turn_id"] = Text(metadata, "working_turn_id"), ["automation_id"] = Text(metadata, "automation_id"),
            ["model"] = Text(metadata, "model_slug"), ["has_versions"] = Flag(metadata, "has_versions"),
            ["content"] = Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length),
            ["raw_zstd"] = compressor.Wrap(raw.GetBuffer().AsSpan(0, (int)raw.Length)).ToArray(),
        };

        static string? SafeId(string? id) => id is { Length: > 0 and <= 256 } && id.All(c =>
            char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ? id : null;

        static void Copy(Utf8JsonWriter writer, JsonElement obj, params ReadOnlySpan<string> names)
        {
            foreach (var name in names)
            {
                var value = Field(obj, name);
                if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Object or JsonValueKind.Array) continue;
                if (value.ValueKind == JsonValueKind.String) writer.WriteString(name, Text(obj, name));
                else { writer.WritePropertyName(name); value.WriteTo(writer); }
            }
        }
    }
}
