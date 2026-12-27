using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Collectors.Android;

public sealed record UsageSample(long Time, string Type, string PackageName, string Activity);
// Uncaptured holds the numeric types left out of Events. An app name is null when the system does not reveal it.
public sealed record UsageBatch(UsageSample[] Events, int[] Uncaptured, Dictionary<string, string?> Apps);
public sealed record DeviceClock(long At, long MonotonicNs, string TimeZone);
internal sealed record Seen(UsageSample Sample, int Count);
// Run is the last one whose baseline is written. A run can be open without one, when its first read failed.
internal sealed record Cursor(bool Paused, bool Allowed, long? EnabledFrom, long? Through, long? LastRead, long? ClockOffset, Seen[] Recent, long? Run);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Cursor))]
[JsonSerializable(typeof(UsageBatch))]
internal partial class UsageJson : JsonSerializerContext;

public static class AndroidCollector
{
    private const string Scope = "usage";
    private const long Overlap = 5 * 60_000, Day = 86_400_000, ClockTolerance = 1000;
    private static readonly Collector Collector = new("android", typeof(AndroidCollector).Assembly);

    public static UsageBatch Decode(string json) =>
        JsonSerializer.Deserialize(json, UsageJson.Default.UsageBatch) ?? throw new InvalidDataException("Missing usage events");

    public static TouchLine[] DecodeTouches(string json) =>
        JsonSerializer.Deserialize(json, TouchJson.Default.TouchLineArray) ?? throw new InvalidDataException("Missing touches");

    // Through is how far the log was read, by whoever asks for the present.
    public static (bool Paused, bool Active, long? LastRead, long? Through) Status(SqliteConnection db)
    {
        var state = Read(db);
        return (state.Paused, state.EnabledFrom != null, state.LastRead, state.Through);
    }

    private static Cursor Read(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        return Parse(cmd.Scalar("SELECT value_json FROM _progress WHERE scope=$p0", Scope) as string);
    }

    private static Cursor Parse(string? text) => text == null ? new(false, false, null, null, null, null, [], null) :
        JsonSerializer.Deserialize(text, UsageJson.Default.Cursor) ?? throw new InvalidDataException("Missing usage cursor");

    private static void Save(SegmentRound round, Cursor state) =>
        round.SetProgress(Scope, JsonSerializer.Serialize(state, UsageJson.Default.Cursor));

    // Android can kill the process between jobs, while the system keeps logging. One run therefore spans all
    // reads from the moment capture is on until it is paused, loses access or the clock is set back.
    private static SegmentStreamWriter Open(Store store) => new(store.Root, AndroidSchema.Schema, Collector.Identity, resumable: true);

    // touches returns the lines after an ID and forgets the ones before, or null when no reader is running.
    public static bool Capture(Store store, long end, bool allowed, bool? pause, DeviceClock clock, Func<long, long, UsageBatch> query,
        Func<long, TouchLine[]?> touches, Func<long>? touchesUntil = null)
    {
        if (IsIdle(store, allowed, pause) is { } idle) return idle;
        var writer = Open(store);
        try
        {
            var state = writer.Run(r => Parse(r.GetProgress(Scope)), confirm: false);
            var paused = pause ?? state.Paused;
            var active = allowed && !paused;
            // A small wall clock adjustment remains covered by the replay window.
            var continuing = allowed && !state.Paused && state.EnabledFrom is long enabled && state.Through is long through &&
                end >= Math.Max(enabled, through - Overlap);
            if (active && !continuing && writer.Resumed)
            {
                writer.Stop();
                writer = Open(store);
            }
            try
            {
                if (continuing && end > state.Through) state = Replay(writer, state, end, clock, query);
                else if (active && !continuing) state = Enable(writer, state, end, clock);
                if (state.EnabledFrom is long since) TouchCapture.Read(writer, since, active ? touchesUntil ?? (() => long.MaxValue) : () => end, touches);
            }
            // A failed final read must not turn a pause or a revocation into a later historical import.
            catch when (!active)
            {
                Disable(writer, state, end, allowed, paused);
                throw;
            }
            if (!active) Disable(writer, state, end, allowed, paused);
            return paused;
        }
        finally { writer.Dispose(); }
    }

    // Opening the app while paused or without access changes nothing, so it leaves no run behind.
    private static bool? IsIdle(Store store, bool allowed, bool? pause)
    {
        if (store.ReadSegmentStreamId("facts", "android") is not string stream) return null;
        var latest = store.LatestSegments("facts", "android", stream)[^1].Path;
        using var db = DatabaseSnapshot.Open(latest, SqliteOpenMode.ReadOnly);
        SegmentContract.Check(db, latest);
        var state = Read(db);
        var paused = pause ?? state.Paused;
        return state.EnabledFrom == null && (paused || !allowed) && (state.Paused, state.Allowed) == (paused, allowed) ? paused : null;
    }

    private static Cursor Replay(SegmentStreamWriter writer, Cursor state, long end, DeviceClock clock, Func<long, long, UsageBatch> query)
    {
        var last = state.Through!.Value;
        var from = Math.Max(state.EnabledFrom!.Value, last - Overlap);
        UsageBatch batch;
        try { batch = query(from, end); }
        catch (Exception e) { writer.RecordReadFailure(e, Scope); throw; }
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var starting = state.Run != writer.RunId;
        return writer.Run(round =>
        {
            if (end - last > Day) round.WriteCoverage(Scope, "replay", last, end, "retention_uncertain");
            // The log also covers the time between the previous run and this one.
            else if (starting) round.WriteCoverage(Scope, "replay", last, end, "complete");
            var next = Observe(round, state, clock, starting, end);
            next = next with { Run = writer.RunId, Through = end, LastRead = now, Recent = Append(round, state.Recent, batch, from, end, now) };
            Save(round, next);
            return next;
        }, observedThrough: end, failureScope: Scope);
    }

    private static Cursor Enable(SegmentStreamWriter writer, Cursor state, long end, DeviceClock clock) => writer.Run(round =>
    {
        if (state.Through is long previous && previous != end)
            round.WriteCoverage(Scope, "replay", Math.Min(previous, end), Math.Max(previous, end),
                end < previous ? "clock_rollback" : "interrupted");
        var next = Observe(round, new(false, true, end, end, state.LastRead, null, [], writer.RunId), clock, true, end);
        Save(round, next);
        return next;
    }, observedThrough: end);

    private static void Disable(SegmentStreamWriter writer, Cursor state, long end, bool allowed, bool paused)
    {
        writer.Run(round =>
        {
            round.WriteChannel(end, Scope, 0, "replay", paused ? "paused" : "permission_denied");
            TouchCapture.Interrupt(round);
            Save(round, state with { Paused = paused, Allowed = allowed, EnabledFrom = null, ClockOffset = null, Recent = [] });
            return true;
        }, confirm: false);
        writer.Stop();
    }

    private static Cursor Observe(SegmentRound round, Cursor state, DeviceClock clock, bool starting, long end)
    {
        if (starting) round.WriteChannel(end, Scope, 1, "replay");
        round.ReconcileSnapshot("system", "time_zone", clock.At, new Dictionary<string, IReadOnlyDictionary<string, object?>>
        {
            [""] = new Dictionary<string, object?> { ["time_zone"] = clock.TimeZone }
        }, writeCoverage: false);
        var offset = clock.At - clock.MonotonicNs / 1_000_000;
        if (!starting && state.ClockOffset is long known && Math.Abs(offset - known) < ClockTolerance) return state;
        round.WriteEvent("clock", clock.At, new Dictionary<string, object?>
        {
            ["event_kind"] = starting ? "snapshot" : "changed", ["monotonic_ns"] = clock.MonotonicNs
        });
        return state with { ClockOffset = offset };
    }

    private static Seen[] Append(SegmentRound round, Seen[] recent, UsageBatch batch, long from, long end, long observed)
    {
        var probe = new DriftProbe(round, "UsageEvents.Event", Scope, observed);
        foreach (var code in batch.Uncaptured) probe.Variant("type", $"code_{code}");
        round.ReconcileSnapshot("app", "app", observed, batch.Apps.ToDictionary(app => app.Key, app => app.Value is { } name
            ? new SnapshotState(new Dictionary<string, object?> { ["name"] = name })
            : new SnapshotState(new Dictionary<string, object?>(), ["name"])), keyInScope: batch.Apps.ContainsKey, writeCoverage: false);

        // No public source ID. Keep multiplicity across overlapping reads, including a
        // temporarily missing row that reappears later. Only the overlap crosses segments.
        var seen = recent.ToDictionary(s => s.Sample, s => s.Count);
        var counts = new Dictionary<UsageSample, int>();
        foreach (var sample in batch.Events)
        {
            if (sample.Time < from || sample.Time >= end) throw new InvalidDataException("Event outside requested range");
            var count = counts[sample] = counts.GetValueOrDefault(sample) + 1;
            if (count <= seen.GetValueOrDefault(sample)) continue;
            round.WriteEvent("usage", observed, new Dictionary<string, object?>
            {
                ["occurred_at"] = sample.Time, ["type"] = sample.Type, ["package_name"] = sample.PackageName,
                ["activity"] = sample.Activity, ["occurrence"] = count
            }, eventAtUtcMs: sample.Time);
            seen[sample] = count;
        }
        return seen.Where(kv => kv.Key.Time >= end - Overlap).Select(kv => new Seen(kv.Key, kv.Value)).ToArray();
    }
}
