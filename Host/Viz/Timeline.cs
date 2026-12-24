using System.Text.Encodings.Web;
using System.Text.Json;

namespace Orisumi.Viz;

// Only for the timeline's aggregates. A window opened in the control room and a visit
// opened from search still need their full titles, tabs and references.
internal sealed class Timeline(Stream output) : IDisposable
{
    private readonly MemoryStream partial = new();
    private readonly Utf8JsonWriter json = new(output, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public void Append(ReadOnlyMemory<byte> bytes)
    {
        while (bytes.Span.IndexOf((byte)'\n') is var end && end >= 0)
        {
            if (partial.Length == 0) Write(bytes[..end]);
            else
            {
                partial.Write(bytes.Span[..end]);
                Finish();
            }
            bytes = bytes[(end + 1)..];
        }
        partial.Write(bytes.Span);
    }

    public void Finish()
    {
        if (partial.Length == 0) return;
        Write(partial.GetBuffer().AsMemory(0, (int)partial.Length));
        partial.SetLength(0);
    }

    private void Write(ReadOnlyMemory<byte> line)
    {
        if (line.IsEmpty) return;
        using var document = JsonDocument.Parse(line);
        var row = document.RootElement;
        var kind = row.GetProperty("kind").GetString();
        ReadOnlySpan<string> fields = kind switch
        {
            "attention" => ["app", "app_id", "remote"],
            "key_press" or "mouse_press" => ["code", "scan_code", "is_extended", "button", "held_ms", "x", "y"],
            "visit" => ["url", "browser"],
            "tool" => ["session"],
            _ => [],
        };
        json.Reset();
        if (fields.IsEmpty) row.WriteTo(json);
        else
        {
            json.WriteStartObject();
            json.WriteString("kind", kind);
            Copy(row, "at");
            if (kind == "attention") Copy(row, "end");
            if (kind is "attention" or "key_press" or "mouse_press") Copy(row, "device");
            if (kind is "attention" or "key_press" or "mouse_press" or "tool") Copy(row, "source");
            json.WriteStartObject("data");
            var data = row.GetProperty("data");
            foreach (var field in fields) Copy(data, field);
            json.WriteEndObject();
            json.WriteEndObject();
        }
        json.Flush();
        output.WriteByte((byte)'\n');
    }

    private void Copy(JsonElement source, string name)
    {
        if (!source.TryGetProperty(name, out var value)) return;
        json.WritePropertyName(name);
        value.WriteTo(json);
    }

    public void Dispose()
    {
        json.Dispose();
        partial.Dispose();
    }
}
