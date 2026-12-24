namespace Orisumi.Query.Day;

internal sealed record FactStamp(long At, FactRef Ref)
{
    internal static FactStamp? Latest(FactStamp? a, FactStamp? b)
    {
        if (a == null || b == null) return a ?? b;
        if (a.Ref.Stream == b.Ref.Stream && a.Ref.Source == b.Ref.Source)
            return a.Ref.Seq > b.Ref.Seq ? a : b;
        return a.At > b.At ? a : b;
    }
}

internal sealed record DaySpan<T>(long Start, long End, T Value, FactStamp? Stamp = null);

internal static class DayTimeline
{
    internal static List<DaySpan<T>> Overlay<T>(IEnumerable<DaySpan<T>> spans, Func<DaySpan<T>, long>? rank = null, bool mergeEqualValues = false)
    {
        var ordered = spans.OrderBy(span => span.Start).ToArray();
        var active = new PriorityQueue<DaySpan<T>, (long Rank, int Index)>();
        var result = new List<DaySpan<T>>();
        var i = 0;
        var at = long.MinValue;
        while (i < ordered.Length || active.Count > 0)
        {
            if (active.Count == 0) at = ordered[i].Start;
            while (i < ordered.Length && ordered[i].Start == at)
            {
                var span = ordered[i];
                active.Enqueue(span, (-(rank?.Invoke(span) ?? span.Start), -i));
                i++;
            }
            while (active.TryPeek(out var expired, out _) && expired.End <= at) active.Dequeue();
            if (!active.TryPeek(out var current, out _)) continue;
            var end = i < ordered.Length ? Math.Min(current.End, ordered[i].Start) : current.End;
            Append(result, new(at, end, current.Value, current.Stamp), mergeEqualValues);
            at = end;
        }
        return result;
    }

    internal static IEnumerable<(long Start, long End, DaySpan<T>? Left, DaySpan<U>? Right)> Align<T, U>(
        IReadOnlyList<DaySpan<T>> left, IReadOnlyList<DaySpan<U>> right)
    {
        var i = 0;
        var j = 0;
        var at = Math.Min(Start(left, i), Start(right, j));
        while (at != long.MaxValue)
        {
            if (i < left.Count && left[i].End == at) i++;
            if (j < right.Count && right[j].End == at) j++;
            var a = Start(left, i) <= at ? left[i] : null;
            var b = Start(right, j) <= at ? right[j] : null;
            var end = Math.Min(a?.End ?? Start(left, i), b?.End ?? Start(right, j));
            if (a is not null || b is not null) yield return (at, end, a, b);
            at = end;
        }

        static long Start<V>(IReadOnlyList<DaySpan<V>> spans, int index) =>
            index < spans.Count ? spans[index].Start : long.MaxValue;
    }

    internal static void Append<T>(List<DaySpan<T>> spans, DaySpan<T> span, bool mergeEqualValues = false)
    {
        if (spans.Count > 0 && spans[^1].End == span.Start &&
            (mergeEqualValues || spans[^1].Stamp == span.Stamp) && EqualityComparer<T>.Default.Equals(spans[^1].Value, span.Value))
            spans[^1] = spans[^1] with { End = span.End };
        else
            spans.Add(span);
    }
}
