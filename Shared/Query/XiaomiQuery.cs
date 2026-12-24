using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

// Corrections supersede earlier observations, but different source devices are independent measurements.
// A night is reported again while it goes on, each time under a later waking, so its bedtime tells it from other nights.
public static class XiaomiQuery
{
    public sealed record SampleSource(string Device, string Account, string? Sid);
    public sealed record HeartRateSample(SampleSource Source, long? Bpm, long? UpdatedAt);
    public sealed record StepSample(SampleSource Source, long? Steps, long? UpdatedAt);
    public sealed record SleepEpisode(SampleSource Source, IReadOnlyList<Interval<string>> Stages, long? UpdatedAt);

    internal readonly record struct Key(string Account, string Metric, string? Sid, long Start, string? SportKey);
    internal sealed record Reading(FactStamp Stamp, long Time, long? Updated, string? Zone, long? Offset, string Content);

    public static IEnumerable<Event<HeartRateSample>> HeartRate(Store store, QueryRange range) =>
        Samples(store, range, "heart_rate").Select(s => new Event<HeartRateSample>(s.Reading.Time,
            new(s.Source, Number(s.Value, "bpm"), s.Reading.Updated), s.Reading.Stamp)).OrderBy(e => e.At);

    public static IEnumerable<Event<StepSample>> Steps(Store store, QueryRange range) =>
        Samples(store, range, "steps").Select(s => new Event<StepSample>(s.Reading.Time,
            new(s.Source, Number(s.Value, "steps"), s.Reading.Updated), s.Reading.Stamp)).OrderBy(e => e.At);

    // Keep the reported boundaries and stages even if the window only intersects part of a sleep.
    public static IEnumerable<Interval<SleepEpisode>> Sleep(Store store, QueryRange range)
    {
        foreach (var sample in Samples(store, range, "sleep").OrderBy(s => Time(s.Value, "bedtime")))
            if (SleepBounds(sample.Value) is { } span && span.Start < range.To && span.End > range.From)
                yield return new(span.Start, span.End, new(sample.Source, Stages(sample.Value).ToArray(), sample.Reading.Updated), sample.Reading.Stamp);
    }

    private static IEnumerable<(SampleSource Source, Reading Reading, JsonNode? Value)> Samples(
        Store store, QueryRange range, string metric)
    {
        if (range.From >= range.To) yield break;
        foreach (var device in FactDevice.Read(store, ["xiaomi"]))
        foreach (var (id, record) in Latest(device.Sources["xiaomi"], range, m => m == metric))
            yield return (new(device.Key, id.Account, id.Sid), record, JsonNode.Parse(record.Content));
    }

    internal static Dictionary<Key, Reading> Latest(IReadOnlyList<FactStream> streams, QueryRange range, Func<string, bool>? wants)
    {
        var latest = new Dictionary<Key, Reading>();
        // Sleep is filed under the time of waking, so a night under way at the end of the range is filed after it.
        foreach (var stream in streams)
        foreach (var row in SegmentRows.Read(stream.Paths, """
            SELECT seq,at,account,metric,sid,sampled_at,updated_at,zone_name,zone_offset,content,sport_key
            FROM sample WHERE sampled_at >= $from AND (sampled_at < $to OR metric='sleep' AND sampled_at < $to + 86400000) ORDER BY seq
            """, range.From, range.To))
        {
            var metric = row.GetString(3);
            if (wants?.Invoke(metric) == false) continue;
            var (time, content) = (row.GetInt64(5), row.GetString(9));
            var start = metric == "sleep" ? Time(JsonNode.Parse(content), "bedtime") ?? time : time;
            var id = new Key(row.GetString(2), metric, row.Text(4), start, row.Text(10));
            var stamp = new FactStamp(row.GetInt64(1), new("xiaomi", stream.Id, row.GetInt64(0)));
            var updated = row.Number(6);
            if (latest.TryGetValue(id, out var old) && (Nullable.Compare(old.Updated, updated) > 0 ||
                old.Updated == updated && FactStamp.Latest(old.Stamp, stamp) == old.Stamp)) continue;
            latest[id] = new(stamp, time, updated, row.Text(7), row.Number(8), content);
        }
        return latest;
    }

    internal static (long Start, long End)? SleepBounds(JsonNode? value) =>
        Time(value, "bedtime") is { } start && Time(value, "wake_up_time") is { } end && start < end ? (start, end) : null;

    internal static IEnumerable<Interval<string>> Stages(JsonNode? value)
    {
        foreach (var item in value?["items"] as JsonArray ?? [])
        {
            if (Time(item, "start_time") is not { } start || Time(item, "end_time") is not { } end) continue;
            var state = Number(item, "state");
            yield return new(start, end,
                state switch { 2 => "deep", 3 => "light", 4 => "rem", 5 => "awake", _ => $"unknown:{state}" });
        }
    }

    private static long? Number(JsonNode? node, string field) =>
        node is JsonObject item && item[field] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private static long? Time(JsonNode? node, string field) => Number(node, field) * 1000;
}
