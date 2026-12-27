using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Collectors.Android;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Phone;

internal sealed record AppUse(long From, long End, string App);
internal sealed record PhoneGap(long From, long End, string Reason);

/// One day on this phone, by the same rules as `orisumi day` and `orisumi overview`: `Uses` is which app was in front while
/// the phone was in use, empty where that isn't known, and `Gaps` where nothing was captured, or nothing tells whether it was
/// in use. `Taps` is null when no reader watched for them.
internal sealed record PhoneDay(bool Paused, long? LastRead, AppUse[] Uses, long UsedMs, int Switches, long? Taps, PhoneGap[] Gaps)
{
    internal static PhoneDay Read(Store store, long begin, long end, long now)
    {
        // A received copy never supplies this device's cursor or its pause switch.
        if (store.ReadSegmentStreamId("facts", "android") is not string id) return new(false, null, [], 0, 0, null, [new(begin, Math.Min(end, now), "none")]);
        (bool Paused, bool Active, long? LastRead, long? Through) status;
        var latest = store.LatestSegments("facts", "android", id)[^1].Path;
        using (var db = DatabaseSnapshot.Open(latest, SqliteOpenMode.ReadOnly))
        {
            SegmentContract.Check(db, latest);
            status = AndroidCollector.Status(db);
        }

        var stream = FactStream.Read(store, "android").Single(stream => stream.Id == id);
        var range = new QueryRange(TimeZoneInfo.Utc, begin, Math.Min(end, now));
        var states = new List<Interval<PresenceState>>();
        var windows = new List<Interval<ActivityWindow>>();
        new AndroidStream(range, states.Add, window => Intervals.Append(windows, window)).Read(stream);
        var presence = ActivityQuery.PresenceFor(states, range);
        var used = presence.Where(span => span.Value.Name == "active").ToList();
        var uses = new List<Interval<string>>();
        foreach (var (from, to, active, window) in Intervals.Align(used, Intervals.Overlay(windows)))
            if (active != null) Intervals.Append(uses, new(from, to, window?.Value.App.Id ?? ""), mergeEqualValues: true);
        var attention = ActivityQuery.AttentionFor("android", presence, windows, []);
        return new(status.Paused, status.LastRead, [.. uses.Select(span => new AppUse(span.Start, span.End, span.Value))],
            used.Sum(span => span.End - span.Start), attention.Zip(attention.Skip(1)).Count(pair => pair.First.Value.App.Id != pair.Second.Value.App.Id),
            CountTaps(stream, range), [.. FindGaps(stream, range, presence, status.Active, status.Through, now)]);
    }

    private static long? CountTaps(FactStream stream, QueryRange range)
    {
        var count = SegmentRows.Read(stream.Paths, "SELECT count(*) FROM touch_press WHERE at >= $from AND at < $to", range.From, range.To).Sum(row => row.GetInt64(0));
        if (count > 0) return count;
        var context = SegmentFolder.LoadStreamContext(stream.Paths, range.From, range.To);
        var turns = context.Channels.Where(channel => channel is { Name: "touch", Available: not null }).ToArray();
        for (var i = 0; i < turns.Length; i++)
        {
            var until = i + 1 < turns.Length && turns[i + 1].Run == turns[i].Run ? turns[i + 1].At : context.Runs[turns[i].Run].End ?? long.MaxValue;
            if (turns[i].Available == 1 && turns[i].At < range.To && until > range.From) return 0;
        }
        return null;
    }

    private static IEnumerable<PhoneGap> FindGaps(FactStream stream, QueryRange range, List<Interval<PresenceState>> presence, bool active, long? through, long now)
    {
        // What was written last holds: hours that were read again can have been paused the second time.
        var reasons = SegmentRows.Read(stream.Paths, """
            SELECT start_at,end_at,evidence FROM _coverage WHERE scope='usage' AND mode='replay' AND evidence!='complete'
            AND end_at > $from AND start_at < $to ORDER BY seq
            """, range.From, range.To).Select(row => new PhoneGap(row.GetInt64(0), row.GetInt64(1), row.GetString(2)))
            .Prepend(new(range.From, range.To, "none")).ToList();
        if (!active && through is long stopped && stopped < now) reasons.Add(new(stopped, now, "interrupted"));
        var why = Intervals.Overlay(reasons.Select((reason, order) => new Interval<(string Reason, int Order)>(reason.From, reason.End, (reason.Reason, order))),
            span => span.Value.Order);
        // While capture is on, the next read still brings what came after the last one.
        var known = active && through is long read ? read : now;
        var gaps = new List<Interval<string>>();
        foreach (var (from, to, state, reason) in Intervals.Align(presence, why))
        {
            if (state?.Value.Name is not ("unobserved" or "unknown") || from >= known) continue;
            Intervals.Append(gaps, new(from, Math.Min(to, known), state.Value.Name == "unknown" ? "unknown" : reason!.Value.Reason), mergeEqualValues: true);
        }
        return gaps.Select(gap => new PhoneGap(gap.Start, gap.End, gap.Value));
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(PhoneDay))]
internal partial class PhoneDayJson : JsonSerializerContext;
