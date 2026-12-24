namespace Orisumi.Query;

public static class Intervals
{
    public static List<(long Start, long End)> Union(IEnumerable<(long Start, long End)> intervals)
    {
        var merged = new List<(long Start, long End)>();
        foreach (var interval in intervals.OrderBy(g => g.Start).ThenBy(g => g.End))
        {
            if (merged.Count > 0 && interval.Start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, interval.End));
            else
                merged.Add(interval);
        }
        return merged;
    }

    // Subtract ordered, disjoint holes from ordered, disjoint spans.
    public static IEnumerable<(long Start, long End)> Except(
        IEnumerable<(long Start, long End)> spans, IReadOnlyList<(long Start, long End)> holes)
    {
        var first = 0;
        foreach (var (start, end) in spans)
        {
            while (first < holes.Count && holes[first].End <= start) first++;
            var at = start;
            for (var i = first; i < holes.Count && holes[i].Start < end; i++)
            {
                if (holes[i].Start > at) yield return (at, holes[i].Start);
                at = Math.Max(at, holes[i].End);
            }
            if (at < end) yield return (at, end);
        }
    }

    // The two inputs may each have overlapping intervals. Each pair is emitted once,
    // when the later of its two starts enters the sweep. Retain evidence via the selector.
    public static IEnumerable<Interval<TResult>> OverlapJoin<TLeft, TRight, TResult>(
        this IEnumerable<Interval<TLeft>> left, IEnumerable<Interval<TRight>> right,
        Func<Interval<TLeft>, Interval<TRight>, TResult> select)
    {
        using var a = left.Where(x => x.Start < x.End).OrderBy(x => x.Start).GetEnumerator();
        using var b = right.Where(x => x.Start < x.End).OrderBy(x => x.Start).GetEnumerator();
        var openLeft = new List<Interval<TLeft>>();
        var openRight = new List<Interval<TRight>>();
        var hasLeft = a.MoveNext();
        var hasRight = b.MoveNext();
        while (hasLeft || hasRight)
        {
            if (!hasRight || hasLeft && a.Current.Start <= b.Current.Start)
            {
                var x = a.Current;
                openRight.RemoveAll(y => y.End <= x.Start);
                foreach (var y in openRight)
                    yield return new(x.Start, Math.Min(x.End, y.End), select(x, y));
                if (hasRight) openLeft.Add(x);
                hasLeft = a.MoveNext();
            }
            else
            {
                var y = b.Current;
                openLeft.RemoveAll(x => x.End <= y.Start);
                foreach (var x in openLeft)
                    yield return new(y.Start, Math.Min(x.End, y.End), select(x, y));
                if (hasLeft) openRight.Add(y);
                hasRight = b.MoveNext();
            }
        }
    }

    // Overlaps count once, including when several audio sessions refer to the same process.
    public static long CoveredMilliseconds<T>(this IEnumerable<Interval<T>> spans) =>
        Union(spans.Where(s => s.Start < s.End).Select(s => (s.Start, s.End))).Sum(s => s.End - s.Start);

    // Keep the input spans, not the gaps between them. A gap equal to maxGap is in the group.
    public static IEnumerable<IReadOnlyList<Interval<T>>> GroupByGap<T>(
        this IEnumerable<Interval<T>> spans, TimeSpan maxGap)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxGap.Ticks, nameof(maxGap));
        var tolerance = maxGap.Ticks / TimeSpan.TicksPerMillisecond;
        var group = new List<Interval<T>>();
        long end = long.MinValue;
        foreach (var span in spans.OrderBy(s => s.Start))
        {
            if (group.Count > 0 && span.Start > end && (ulong)(span.Start - end) > (ulong)tolerance)
            {
                yield return group;
                group = [];
            }
            group.Add(span);
            end = Math.Max(end, span.End);
        }
        if (group.Count > 0) yield return group;
    }

    // Highest rank wins. On ties prefer the later start, then the later input.
    public static List<Interval<T>> Overlay<T>(IEnumerable<Interval<T>> spans, Func<Interval<T>, long>? rank = null, bool mergeEqualValues = false)
    {
        var ordered = spans.OrderBy(span => span.Start).ToArray();
        var active = new PriorityQueue<Interval<T>, (long Rank, int Index)>();
        var result = new List<Interval<T>>();
        var i = 0;
        var at = long.MinValue;
        while (i < ordered.Length || active.Count > 0)
        {
            if (active.Count == 0) at = ordered[i].Start;
            while (i < ordered.Length && ordered[i].Start == at)
            {
                var span = ordered[i];
                active.Enqueue(span, (~(rank?.Invoke(span) ?? span.Start), -i));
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

    // Split two ordered, disjoint inputs at every boundary. Keep one-sided spans as well.
    public static IEnumerable<(long Start, long End, Interval<T>? Left, Interval<U>? Right)> Align<T, U>(
        IReadOnlyList<Interval<T>> left, IReadOnlyList<Interval<U>> right)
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

        static long Start<V>(IReadOnlyList<Interval<V>> spans, int index) =>
            index < spans.Count ? spans[index].Start : long.MaxValue;
    }

    public static void Append<T>(List<Interval<T>> spans, Interval<T> span, bool mergeEqualValues = false)
    {
        if (spans.Count > 0 && spans[^1].End == span.Start &&
            (mergeEqualValues || spans[^1].Stamp == span.Stamp) && EqualityComparer<T>.Default.Equals(spans[^1].Value, span.Value))
            spans[^1] = spans[^1] with { End = span.End };
        else
            spans.Add(span);
    }
}
