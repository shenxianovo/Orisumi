using System.Text.Json.Nodes;
using Orisumi.Query;

namespace Orisumi.Cli;

internal sealed record EventEntry(long At, long? End, string? Device, string? DeviceName, string Source,
    string Kind, string Summary, string? Ref, long? ObservedAt, JsonObject Data, IReadOnlyList<Observer> ObservedBy)
{
    public void Write(JsonOutput output, QueryRange range) => output.WriteObject(json =>
    {
        json.WriteString("at", range.Format(At));
        if (End is long end) json.WriteString("end", range.Format(end));
        json.WriteString("device", Device);
        json.WriteString("device_name", DeviceName);
        Observer.Write(json, ObservedBy);
        json.WriteString("source", Source);
        json.WriteString("kind", Kind);
        json.WriteString("summary", Summary);
        if (Ref != null) json.WriteString("ref", Ref);
        if (ObservedAt is long observed) json.WriteString("observed_at", range.Format(observed));
        json.WritePropertyName("data");
        Data.WriteTo(json);
    });
}

internal sealed class EventSink(FactDevice? device, QueryRange range, string[] sources, string[] kinds, string? match,
    IReadOnlyDictionary<(string Source, string Stream), FactDevice> byStream)
{
    internal FactDevice Facts => device ?? throw new InvalidOperationException("No local device for shared activities");
    internal QueryRange Range => range;
    internal AgentWindows Agents { get; } = new();
    internal List<Interval<AccompanyingFact>> Accompanying { get; } = [];
    internal bool NeedsIdleFacts => device != null && ActivityQuery.HasDesktop(device) && Emits(device.Platform) && Wants("presence");
    internal bool NeedsAttention => device != null && ActivityQuery.HasPresence(device) && Emits(device.Platform) && Wants("attention");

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
        var line = EventText.Summary(summary ?? "");
        if (match != null && !line.Contains(match, StringComparison.OrdinalIgnoreCase) &&
            fullText?.Contains(match, StringComparison.OrdinalIgnoreCase) != true && !Matches(data, match)) return;
        var shared = source is "x" or "bilibili" or "chatgpt" or "xiaomi";
        Entries.Add(new(at, end, device?.Key, device?.Name, source, kind, line, stamp?.Ref.ToString(),
            stamp?.At > at + 300_000 ? stamp.At : null, data, shared ? Observer.Resolve(stamp, byStream) : []));
    }

    private static bool Matches(JsonNode? node, string match) => node switch
    {
        JsonValue value => value.TryGetValue<string>(out var text) && text.Contains(match, StringComparison.OrdinalIgnoreCase),
        JsonObject fields => fields.Any(p => Matches(p.Value, match)),
        JsonArray items => items.Any(item => Matches(item, match)),
        _ => false
    };
}
