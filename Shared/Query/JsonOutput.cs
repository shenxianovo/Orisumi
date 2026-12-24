using System.Buffers;
using System.Text.Json;
using Orisumi.Capture.Storage;

namespace Orisumi.Query;

// Consume one complete UTF-8 object at a time. The caller owns the framing (CLI lines or HTTP bytes).
public sealed class JsonOutput(Action<ReadOnlySpan<byte>> consume)
{
    private readonly ArrayBufferWriter<byte> buffer = new();

    public void WriteObject(Action<Utf8JsonWriter> fields) => WriteObject(fields, TranscriptJson.Options);

    internal void WriteObject(Action<Utf8JsonWriter> fields, JsonWriterOptions options)
    {
        buffer.ResetWrittenCount();
        using (var json = new Utf8JsonWriter(buffer, options))
        {
            json.WriteStartObject();
            fields(json);
            json.WriteEndObject();
        }
        consume(buffer.WrittenSpan);
    }
}
