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
}
