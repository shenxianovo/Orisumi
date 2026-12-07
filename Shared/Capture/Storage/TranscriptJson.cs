using System.Text.Encodings.Web;
using System.Text.Json;

namespace Orisumi.Capture.Storage;

public static class TranscriptJson
{
    public static JsonWriterOptions Options => new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static byte[] WithoutThinking(JsonElement record, byte[]? original = null)
    {
        if (original != null && !HasPrivateContent(record)) return original;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, Options))
            Write(writer, record);
        return stream.ToArray();
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    if (property.Name is "thinking" or "signature" || IsPrivateBlock(property.Value)) continue;
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                    if (!IsPrivateBlock(item)) Write(writer, item);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private static bool HasPrivateContent(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => IsPrivateBlock(value) || value.EnumerateObject().Any(p =>
            p.Name is "thinking" or "signature" || HasPrivateContent(p.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(HasPrivateContent),
        _ => false,
    };

    private static bool IsPrivateBlock(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String && type.GetString() is "thinking" or "redacted_thinking" or "signature";
}
