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

    internal static FactStamp? Latest(FactStamp? a, FactStamp? b)
    {
        if (a == null || b == null) return a ?? b;
        if (a.Ref.Stream == b.Ref.Stream && a.Ref.Source == b.Ref.Source)
            return a.Ref.Seq > b.Ref.Seq ? a : b;
        return a.EffectiveAt > b.EffectiveAt ? a : b;
    }
}
