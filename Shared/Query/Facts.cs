using System.Text.Json;

namespace Orisumi.Query;

// Local state identity. A key can recur in another table, stream or run.
// Compare Id for identity, not all the properties of a snapshot.
public sealed record EntityKey(string Source, string Stream, long Run, string Kind, string Key);
public sealed record Entity<T>(EntityKey Id, T Value, FactStamp? Stamp = null);

// Times are Unix milliseconds. A source can report a fact long after it happened.
public sealed record Event<T>(long At, T Value, FactStamp? Stamp = null);

// Half-open [Start, End). Synthetic spans such as a gap in observations may have no stamp.
public sealed record Interval<T>(long Start, long End, T Value, FactStamp? Stamp = null);

public sealed record FactStamp(long At, FactRef Ref)
{
    // A baseline after a missing segment can take effect later than the stored observation.
    public long EffectiveAt { get; init; } = At;

    // Evidence points directly at stored rows. Merging already combined results never nests the evidence.
    public IReadOnlyList<FactStamp> Observations { get; init; } = [];

    public FactStamp WithObservations(IEnumerable<FactStamp> observations)
    {
        var rows = observations.Prepend(this).SelectMany(s => s.Observations.Count > 0 ? s.Observations : [s])
            .OrderBy(s => s.At).ThenBy(s => s.Ref.ToString(), StringComparer.Ordinal)
            .DistinctBy(s => s.Ref).ToArray();
        return this with { Observations = rows };
    }

    internal static FactStamp? Latest(FactStamp? a, FactStamp? b)
    {
        if (a == null || b == null) return a ?? b;
        if (a.Ref.Stream == b.Ref.Stream && a.Ref.Source == b.Ref.Source)
            return a.Ref.Seq > b.Ref.Seq ? a : b;
        return a.EffectiveAt > b.EffectiveAt ? a : b;
    }
}

public sealed record Observer(string Device, string? DeviceName, string Ref)
{
    internal static Observer[] Resolve(FactStamp? stamp, IReadOnlyDictionary<(string Source, string Stream), FactDevice> byStream)
    {
        if (stamp == null) return [];
        IReadOnlyList<FactStamp> rows = stamp.Observations.Count == 0 ? [stamp] : stamp.Observations;
        // WithObservations already orders evidence by observation time and ref. Device rules may
        // map multiple streams to the same host, so deduplicate after resolving those rules.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var observers = new List<Observer>();
        foreach (var row in rows)
        {
            var host = byStream[(row.Ref.Source, row.Ref.Stream)];
            if (seen.Add(host.Key)) observers.Add(new(host.Key, host.Name, row.Ref.ToString()));
        }
        return [.. observers];
    }

    internal static void Write(Utf8JsonWriter json, FactStamp? stamp, IReadOnlyDictionary<(string Source, string Stream), FactDevice> byStream) =>
        Write(json, Resolve(stamp, byStream));

    internal static void Write(Utf8JsonWriter json, IReadOnlyList<Observer> observers)
    {
        if (observers.Count == 0) return;
        json.WriteStartArray("observed_by");
        foreach (var row in observers)
        {
            json.WriteStartObject();
            json.WriteString("device", row.Device);
            json.WriteString("device_name", row.DeviceName);
            json.WriteString("ref", row.Ref);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }
}
