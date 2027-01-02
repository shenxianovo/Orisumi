using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Segments;

namespace Orisumi.Collectors.Android;

public sealed record PhoneSensors(LocationBatch Location, WifiSnapshot? Wifi);
public sealed record LocationBatch(string BootId, string State, string Mode, LocationSample[] Samples, string? PollError = null);
// Passive fixes carry the boot and queue ID from delivery. A poll has ID zero and belongs to the current boot.
public sealed record LocationSample(long Id, long ObservedAt, long FixedAt, long ElapsedRealtimeNs, string Provider,
    string Trigger, double Latitude, double Longitude, double? AccuracyM = null, double? AltitudeM = null,
    double? VerticalAccuracyM = null, double? SpeedMps = null, double? SpeedAccuracyMps = null, double? BearingDeg = null,
    double? BearingAccuracyDeg = null, bool IsMock = false, string? BootId = null);
public sealed record WifiSnapshot(long ObservedAt, bool Connected, string? Ssid, string? Bssid, string? UnavailableReason = null);

internal sealed record Fix(string Provider, long ElapsedRealtimeNs, double Latitude, double Longitude);
internal sealed record LocationCursor(bool Open, string? Reason, string Mode, long? EnabledElapsedNs, long Run, string BootId,
    Fix[] Recent, long After);
internal sealed record WifiCursor(bool Open, string? Reason, long Run);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(PhoneSensors))]
[JsonSerializable(typeof(LocationCursor))]
[JsonSerializable(typeof(WifiCursor))]
internal partial class SensorJson : JsonSerializerContext;

internal static class LocationCapture
{
    private static LocationCursor? Location(string? json) => json == null ? null :
        JsonSerializer.Deserialize(json, SensorJson.Default.LocationCursor);
    private static WifiCursor? Wifi(string? json) => json == null ? null :
        JsonSerializer.Deserialize(json, SensorJson.Default.WifiCursor);

    internal static bool Idle(PhoneSensors? sensors, bool paused, string? location, string? wifi)
    {
        if (sensors == null) return true;
        var batch = sensors.Location;
        if (batch.Samples.Length != 0) return false;
        if (paused) return Location(location)?.Reason == "paused" && Wifi(wifi)?.Reason == "paused";
        return batch.State != "available" && Location(location) is { } last && last.Reason == batch.State &&
            last.Mode == batch.Mode && last.BootId == batch.BootId && sensors.Wifi is { } sample &&
            WifiReason(sample) is { } reason && Wifi(wifi)?.Reason == reason;
    }

    internal static void Write(SegmentRound round, long end, long elapsedNs, bool paused, PhoneSensors? sensors)
    {
        var last = Location(round.GetProgress("location"));
        // Even when the queue is unreadable a pause must close every previously opened channel.
        if (sensors == null && last == null) return;
        var batch = sensors?.Location ?? new LocationBatch(last!.BootId, "paused", last.Mode, []);
        var reason = paused ? "paused" : batch.State == "available" ? null : batch.State;
        var open = reason == null;
        var mode = paused ? last?.Mode ?? batch.Mode : batch.Mode;
        if (last?.Run != round.RunId || last.Reason != reason || last.Mode != mode)
            round.WriteChannel(end, "location", open ? 1 : 0, mode, reason);

        // A monotonic timestamp belongs to one boot. Start a fresh cache boundary after a restart.
        var enabled = last?.BootId == batch.BootId ? last.EnabledElapsedNs : null;
        if (open) enabled ??= elapsedNs;
        var boot = last?.BootId ?? batch.BootId;
        var recent = last?.Recent.ToList() ?? [];
        // An acknowledgement can be lost even for a batch larger than the recent-fix window.
        var after = last?.After ?? 0;
        foreach (var sample in batch.Samples)
        {
            if (sample.Id > 0 && sample.Id <= after) continue;
            after = Math.Max(after, sample.Id);
            if (!open && sample.ObservedAt >= end) continue;
            var sampleBoot = sample.BootId ?? batch.BootId;
            // Drain the previous boot against its own boundary. Passive deliveries on a continuously
            // enabled channel can precede the first poll of the new boot.
            var since = last is { Open: true } && sampleBoot == last.BootId ? last.EnabledElapsedNs :
                last is { Open: true } && sample.Id > 0 ? 0L : sampleBoot == batch.BootId ? enabled : null;
            if (since == null || sample.ElapsedRealtimeNs < since) continue;
            if (boot != sampleBoot) recent.Clear();
            boot = sampleBoot;
            if (recent.Any(f => f.ElapsedRealtimeNs == sample.ElapsedRealtimeNs &&
                (f.Provider == sample.Provider || f.Latitude == sample.Latitude && f.Longitude == sample.Longitude))) continue;
            recent.Add(new(sample.Provider, sample.ElapsedRealtimeNs, sample.Latitude, sample.Longitude));
            if (recent.Count > 64) recent.RemoveAt(0);
            round.WriteEvent("location", sample.ObservedAt, new Dictionary<string, object?>
            {
                ["fixed_at"] = sample.FixedAt, ["elapsed_realtime_ns"] = sample.ElapsedRealtimeNs,
                ["provider"] = sample.Provider, ["trigger"] = sample.Trigger,
                ["latitude"] = sample.Latitude, ["longitude"] = sample.Longitude, ["accuracy_m"] = sample.AccuracyM,
                ["altitude_m"] = sample.AltitudeM, ["vertical_accuracy_m"] = sample.VerticalAccuracyM,
                ["speed_mps"] = sample.SpeedMps, ["speed_accuracy_mps"] = sample.SpeedAccuracyMps,
                ["bearing_deg"] = sample.BearingDeg, ["bearing_accuracy_deg"] = sample.BearingAccuracyDeg,
                ["is_mock"] = sample.IsMock ? 1 : 0
            }, eventAtUtcMs: sample.FixedAt);
        }
        if (open && batch.PollError is { } error) round.WriteCoverage("location", "poll", end, end, "read_failed", error);
        var next = new LocationCursor(open, reason, mode, open ? enabled : null, round.RunId, batch.BootId,
            boot == batch.BootId ? [.. recent] : [], after);
        round.SetProgress("location", JsonSerializer.Serialize(next, SensorJson.Default.LocationCursor));
        WriteWifi(round, end, paused, sensors?.Wifi);
    }

    private static string? Readable(string? value) => value is "" or "<unknown ssid>" or "02:00:00:00:00:00" ? null : value;

    private static string? WifiReason(WifiSnapshot sample) =>
        sample.Connected && Readable(sample.Ssid) == null && Readable(sample.Bssid) == null ? sample.UnavailableReason : null;

    private static void WriteWifi(SegmentRound round, long end, bool paused, WifiSnapshot? sample)
    {
        if (!paused && sample == null) return;
        var reason = paused ? "paused" : WifiReason(sample!);
        var next = new WifiCursor(reason == null, reason, round.RunId);
        if (Wifi(round.GetProgress("wifi")) != next)
        {
            round.WriteChannel(paused ? end : sample!.ObservedAt, "wifi", next.Open ? 1 : 0, "poll", reason);
            round.SetProgress("wifi", JsonSerializer.Serialize(next, SensorJson.Default.WifiCursor));
        }
        if (paused) return;
        var values = new Dictionary<string, object?>
        {
            ["ssid"] = sample!.Connected ? Readable(sample.Ssid) : "",
            ["bssid"] = sample.Connected ? Readable(sample.Bssid) : ""
        };
        var unknown = values.Where(p => p.Value == null).Select(p => p.Key).ToArray();
        round.ReconcileSnapshot("wifi", "wifi", sample.ObservedAt, new Dictionary<string, SnapshotState>
        {
            [""] = new(values, unknown)
        }, writeCoverage: false);
    }
}
