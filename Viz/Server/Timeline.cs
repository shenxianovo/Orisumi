using Orisumi.Query;

namespace Orisumi.Viz;

// Only aggregates use this projection. Search and detail views request the full event.
internal static class Timeline
{
    internal static void Write(JsonOutput output, EventEntry entry, QueryRange range)
    {
        string[] fields = entry.Kind switch
        {
            "attention" => ["app", "app_id", "remote"],
            "key_press" or "mouse_press" => ["code", "scan_code", "is_extended", "button", "held_ms", "x", "y"],
            "visit" => ["url", "browser"],
            "tool" => ["session"],
            _ => [],
        };
        if (fields.Length == 0)
        {
            entry.Write(output, range);
            return;
        }
        output.WriteObject(json =>
        {
            json.WriteString("kind", entry.Kind);
            json.WriteString("at", range.Format(entry.At));
            if (entry.Kind == "attention" && entry.End is long end) json.WriteString("end", range.Format(end));
            if (entry.Kind is "attention" or "key_press" or "mouse_press") json.WriteString("device", entry.Device);
            if (entry.Kind != "visit") json.WriteString("source", entry.Source);
            json.WriteStartObject("data");
            foreach (var field in fields)
            {
                if (!entry.Data.TryGetPropertyValue(field, out var value)) continue;
                json.WritePropertyName(field);
                if (value == null) json.WriteNullValue();
                else value.WriteTo(json);
            }
            json.WriteEndObject();
        });
    }
}
