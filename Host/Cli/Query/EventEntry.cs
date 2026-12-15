using System.Text.Json.Nodes;
using Orisumi.Cli.Day;

namespace Orisumi.Cli;

internal sealed record EventEntry(long At, long? End, string Device, string? DeviceName, string Source,
    string Kind, string Summary, string? Ref, long? ObservedAt, JsonObject Data)
{
    internal void Write(TextWriter output, QueryRange range) => JsonLine.Write(output, json =>
    {
        json.WriteString("at", range.Format(At));
        if (End is long end) json.WriteString("end", range.Format(end));
        json.WriteString("device", Device);
        json.WriteString("device_name", DeviceName);
        json.WriteString("source", Source);
        json.WriteString("kind", Kind);
        json.WriteString("summary", Summary);
        if (Ref != null) json.WriteString("ref", Ref);
        if (ObservedAt is long observed) json.WriteString("observed_at", range.Format(observed));
        json.WritePropertyName("data");
        Data.WriteTo(json);
    });
}

internal sealed class EventSink(FactDevice device, string[] sources, string[] kinds, string? match)
{
    internal List<EventEntry> Entries { get; } = [];
    // A source can be read only as input to another source's entries, e.g. Chrome tabs for desktop attention.
    internal bool Emits(string source) => sources.Length == 0 || sources.Contains(source);
    internal bool Wants(string kind) => kinds.Length == 0 ? kind is not ("key_press" or "mouse_press") : kinds.Contains(kind);
    internal bool Names(string kind) => kinds.Contains(kind);
    // True when --kind names something outside the given tables.
    internal bool NamesAny(string[] covered) => kinds.Any(k => !covered.Contains(k));

    internal void Add(string source, string kind, long at, string? summary, FactStamp? stamp, JsonObject data,
        long? end = null, string? fullText = null)
    {
        if (!Emits(source)) return;
        var line = Summary(summary ?? "");
        if (match != null && !line.Contains(match, StringComparison.OrdinalIgnoreCase) &&
            fullText?.Contains(match, StringComparison.OrdinalIgnoreCase) != true && !Matches(data, match)) return;
        Entries.Add(new(at, end, device.Key, device.Name, source, kind, line, stamp?.Ref.ToString(),
            stamp?.At > at + 300_000 ? stamp.At : null, data));
    }

    private static bool Matches(JsonNode? node, string match) => node switch
    {
        JsonValue value => value.TryGetValue<string>(out var text) && text.Contains(match, StringComparison.OrdinalIgnoreCase),
        JsonObject fields => fields.Any(p => Matches(p.Value, match)),
        JsonArray items => items.Any(item => Matches(item, match)),
        _ => false
    };

    internal static string Summary(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        if (line.Length <= 200) return line;
        var length = 0;
        var count = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (++count == 200) return length + rune.Utf16SequenceLength == line.Length ? line : line[..length] + "…";
            length += rune.Utf16SequenceLength;
        }
        return line;
    }
}
