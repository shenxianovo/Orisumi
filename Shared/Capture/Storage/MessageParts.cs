using System.Text.Json;

namespace Orisumi.Capture.Storage;

// The visible blocks of one dialogue message, in source order. Media bytes and signed links stay out of the parts.
public static class MessageParts
{
    public static void Write(Utf8JsonWriter writer, string type, string? text = null, string? reference = null)
    {
        writer.WriteStartObject();
        writer.WriteString("type", type);
        if (text is not null) writer.WriteString("text", text);
        if (reference is not null) writer.WriteString("ref", reference);
        writer.WriteEndObject();
    }

    public static string Text(JsonElement parts) => parts.ValueKind != JsonValueKind.Array ? "" :
        string.Join('\n', parts.EnumerateArray().Select(part => String(part, "type") switch
        {
            "text" or "audio_transcript" => String(part, "text"),
            "image" => "[image]",
            "document" => "[document]",
            _ => null,
        }).Where(text => text is not null));

    // Null when absent, not a string, or holding an unpaired surrogate, which JSON allows and .NET cannot decode.
    public static string? String(JsonElement value, string key)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out var field) ||
            field.ValueKind != JsonValueKind.String) return null;
        try { return field.GetString(); }
        catch (InvalidOperationException) { return null; }
    }
}
