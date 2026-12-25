using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Viz;

internal static class Health
{
    private sealed record Stage(long Start, long End, string Name);

    // A short report can have no stages. Only this fallback used the clipped report boundaries.
    private static IEnumerable<Stage[]> Reports(Store store, QueryRange range) =>
        XiaomiQuery.Sleep(store, range).Select(s => s.Value.Stages.Count > 0
            ? s.Value.Stages.Select(t => new Stage(t.Start, t.End, t.Value)).ToArray()
            : [new Stage(Math.Max(s.Start, range.From), Math.Min(s.End, range.To), "asleep")]);

    internal static object Nights(Store store, ViewRange view)
    {
        var nights = new List<List<Stage>>();
        foreach (var report in Reports(store, view.Extend(1, 1)).OrderBy(r => r[0].Start))
        {
            // Viz compares the last stage with the next first stage. Exactly three hours starts another night.
            if (nights.Count == 0 || report[0].Start - nights[^1][^1].End >= 3 * 3_600_000)
                nights.Add([]);
            nights[^1].AddRange(report);
        }
        return nights.Select(night => new
        {
            date = view.DayAt(night.Max(s => s.End)),
            asleepMs = Intervals.Union(night.Where(t => t.Name != "awake").Select(t => (t.Start, t.End))).Sum(t => t.End - t.Start),
            stages = night.Select(s => new { s.Start, s.End, stage = s.Name })
        });
    }

    internal static object Pulse(Store store, ViewRange view)
    {
        var start = view.Start(view.First);
        var end = view.Start(view.First.AddDays(1));
        var size = (end - start) / (double)ViewRange.Bins;
        var early = view.Range with { From = start - (long)(size * ViewRange.Before) };
        // The mean of every five minutes, from the bins ahead of the day on. Nothing is measured as zero.
        double?[] Means(IEnumerable<(long At, long? Value)> samples)
        {
            var means = new double?[ViewRange.Before + ViewRange.Bins];
            foreach (var bin in samples.Where(e => e.Value is not (null or 0)).GroupBy(e => (int)Math.Floor((e.At - start) / size) + ViewRange.Before))
                means[bin.Key] = bin.Average(e => e.Value);
            return means;
        }
        var heart = Means(XiaomiQuery.HeartRate(store, early).Select(e => (e.At, e.Value.Bpm)));
        var stress = Means(XiaomiQuery.Stress(store, early).Select(e => (e.At, e.Value.Stress)));
        var spo2 = Means(XiaomiQuery.Spo2(store, early).Select(e => (e.At, e.Value.Percent)));

        // The band and the phone count the same walk. Of every five minutes only the one that counted more is taken.
        var steps = new long[ViewRange.Bins * 5];
        foreach (var bin in XiaomiQuery.Steps(store, view.Range).GroupBy(e => (int)((e.At - start) / size)))
        foreach (var e in bin.GroupBy(e => e.Value.Source).MaxBy(source => source.Sum(e => e.Value.Steps ?? 0))!)
            steps[(int)((e.At - start) / (size / 5))] += e.Value.Steps ?? 0;

        var night = Reports(store, early).SelectMany(r => r).Where(s => s.Start < end).OrderBy(s => s.Start)
            .Select(s => new { s.Start, end = Math.Min(s.End, end), stage = s.Name });
        var vitals = XiaomiQuery.Sleep(store, early).Where(s => s.Value.Vitals != new XiaomiQuery.SleepVitals(null, null, null, null))
            .Select(s => new
            {
                s.Start, s.End, spo2 = s.Value.Vitals.AverageSpo2, lowest = s.Value.Vitals.LowestSpo2,
                hrv = s.Value.Vitals.AverageHrvMs, breaths = s.Value.Vitals.BreathsPerMinute
            });
        return new { heart, stress, spo2, steps, night, vitals };
    }
}
