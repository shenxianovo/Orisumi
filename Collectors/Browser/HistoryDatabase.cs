using System.Globalization;
using System.Text.Json;
using Orisumi.Capture.Segments;
using Observation = Orisumi.Collectors.Browser.BrowserDatabase.Observation;

namespace Orisumi.Collectors.Browser;

internal static class HistoryDatabase
{
    private const long Minute = 60_000;
    internal sealed record Range(string Direction, long Cursor, long StartTime, long EndTime);
    internal sealed record Progress(long Forward, long Backfill, List<long[]> SeenRanges, HashSet<string> SeenOtherIds);

    internal static void Initialize(SegmentRound round, string profile, long now)
    {
        if (round.GetProgress("history:" + profile) == null) Save(round, profile, new(now, now, [], []));
    }

    private static Progress Read(SegmentRound round, string profile) =>
        JsonSerializer.Deserialize(round.GetProgress("history:" + profile)!, BrowserJson.Default.Progress)!;

    private static void Save(SegmentRound round, string profile, Progress progress) =>
        round.SetProgress("history:" + profile, JsonSerializer.Serialize(progress, BrowserJson.Default.Progress));

    internal static Range? Next(SegmentRound round, string profile, long now)
    {
        var progress = Read(round, profile);
        if (now - progress.Forward >= Minute / 2)
            return new("forward", progress.Forward, Math.Max(0, progress.Forward - Minute), Math.Min(now, progress.Forward + 60 * Minute));
        return progress.Backfill > 0 ? new("backfill", progress.Backfill, 0, progress.Backfill) : null;
    }

    internal static void Capture(Observation o)
    {
        if (o.Kind == "removed")
        {
            o.Round.WriteCoverage("history", "replay", o.Time, o.Time, "source_records_removed");
            return;
        }
        if (o.Kind != "range") throw new InvalidDataException("invalid history delivery");
        var data = o.Data;
        var forward = data.Text("direction") switch { "forward" => true, "backfill" => false,
            _ => throw new InvalidDataException("invalid history range direction") };
        var cursor = data.RequiredInteger("cursor");
        var start = data.RequiredInteger("startTime");
        var end = data.RequiredInteger("endTime");
        if (start < 0 || end < start || cursor <= 0 ||
            (forward ? start != Math.Max(0, cursor - Minute) || end <= cursor : end != cursor || start >= cursor))
            throw new InvalidDataException("invalid history range boundaries");

        var progress = Read(o.Round, o.Profile);
        foreach (var page in data.Field("pages").Elements())
        {
            if (page.Text("url") is not { Length: > 0 } url) throw new InvalidDataException("missing history URL");
            var key = $"{o.Browser}/{o.Profile}/{url}";
            if (page.Text("title") is { } title && !string.IsNullOrWhiteSpace(title) && !(o.Round.GetState("page", key)?.At > o.Time))
                o.Patch("page", key, Observation.Fields(new() { ["browser"] = o.Browser, ["profile_id"] = o.Profile, ["url"] = url, ["title"] = title }));
            foreach (var visit in page.Field("visits").Elements())
            {
                if (visit.Text("visitId") is not { Length: > 0 } id || visit.Field("visitTime") is not { ValueKind: JsonValueKind.Number } t || t.GetDouble() < 1)
                    throw new InvalidDataException("invalid browser visit");
                var at = (long)t.GetDouble();
                // Deduplicate strictly by visitId identity (interval-compressed numeric IDs + fallback string set),
                // so late-synced visits with older timestamps are never dropped.
                if (!MarkSeen(progress, id)) continue;
                o.Round.WriteEvent("visit", o.Time, new Dictionary<string, object?> { ["browser"] = o.Browser, ["profile_id"] = o.Profile,
                    ["visit_id"] = id, ["visited_at"] = at, ["url"] = url, ["transition"] = visit.Text("transition"),
                    ["referring_visit_id"] = visit.Text("referringVisitId") switch { "0" => "", "" => null, var referrer => referrer },
                    ["is_local"] = visit.Flag("isLocal") }, eventAtUtcMs: at);
            }
        }
        if (cursor == (forward ? progress.Forward : progress.Backfill))
        {
            progress = forward ? progress with { Forward = end } : progress with { Backfill = start };
            o.Round.WriteCoverage("history", "replay", start, end, "range_read");
        }
        Save(o.Round, o.Profile, progress);
    }

    private static bool MarkSeen(Progress progress, string id)
    {
        if (long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) &&
            numeric.ToString(CultureInfo.InvariantCulture) == id)
            return TryAddNumeric(progress.SeenRanges, numeric);
        return progress.SeenOtherIds.Add(id);
    }

    private static bool TryAddNumeric(List<long[]> ranges, long value)
    {
        int lo = 0, hi = ranges.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (ranges[mid][1] < value) lo = mid + 1;
            else hi = mid;
        }
        if (lo < ranges.Count && ranges[lo][0] <= value) return false;
        var mergePrev = lo > 0 && ranges[lo - 1][1] + 1 == value;
        var mergeNext = lo < ranges.Count && value + 1 == ranges[lo][0];
        if (mergePrev && mergeNext)
        {
            ranges[lo - 1][1] = ranges[lo][1];
            ranges.RemoveAt(lo);
        }
        else if (mergePrev) ranges[lo - 1][1] = value;
        else if (mergeNext) ranges[lo][0] = value;
        else ranges.Insert(lo, [value, value]);
        return true;
    }
}
