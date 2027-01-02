using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Segments;

namespace Orisumi.Collectors.Android;

public sealed record NotificationBatch(string State, ListenerEvent[] Events, string? MediaState = null,
    MediaSession[]? CurrentMedia = null);
public sealed record ListenerEvent(long Id, long ObservedAt, string Kind, NotificationSample[]? Notifications = null,
    NotificationSample? Notification = null, MediaSession[]? Media = null, MediaSession? Session = null,
    string? Key = null, string? Scope = null);
public sealed record NotificationSample(long OccurredAt, string EventKind, string Key, string PackageName,
    string? ChannelId, string? Category, string? GroupKey, bool IsOngoing, bool IsGroupSummary, string? RemoveReason);
public sealed record MediaSession(string Key, string PackageName, string State, double? Speed, long? PositionMs,
    string? Title, string? Artist, string? Album, long? DurationMs);

internal sealed record NotificationCursor(long After, long Alive, long Run, bool NotificationOpen, string? NotificationReason,
    bool MediaOpen, string? MediaReason, HashSet<string> MediaKeys);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(NotificationBatch))]
[JsonSerializable(typeof(NotificationCursor))]
internal partial class NotificationJson : JsonSerializerContext;

internal static class NotificationCapture
{
    private const string Scope = "notification", Media = "media_session";

    private static NotificationCursor? Read(string? json) => json == null ? null :
        JsonSerializer.Deserialize(json, NotificationJson.Default.NotificationCursor);

    internal static bool Idle(NotificationBatch? batch, bool paused, string? json)
    {
        if (batch == null) return true;
        if (batch.Events.Length != 0 || !paused && batch.State == "connected") return false;
        var reason = paused ? "paused" : batch.State;
        return Read(json) is { } last && last.NotificationReason == reason && last.MediaReason == reason;
    }

    private sealed class Channel(SegmentRound round, string name, bool starting, bool open, string? reason)
    {
        public bool Open { get; private set; } = open;
        public string? Reason { get; private set; } = reason;

        public void Set(long at, string? problem)
        {
            if (!starting && Reason == problem) return;
            starting = false;
            Reason = problem;
            Open = problem == null;
            round.WriteChannel(at, name, Open ? 1 : 0, "notify", problem);
        }
    }

    internal static void Write(SegmentRound round, long end, bool paused, NotificationBatch? batch)
    {
        var last = Read(round.GetProgress(Scope));
        if (batch == null && last == null) return;
        var after = last?.After ?? 0;
        var alive = last?.Alive ?? end;
        var keys = last?.MediaKeys ?? [];
        var starting = last?.Run != round.RunId;
        var notifications = new Channel(round, Scope, starting, last?.NotificationOpen == true, last?.NotificationReason);
        var media = new Channel(round, Media, starting, last?.MediaOpen == true, last?.MediaReason);
        var needsSnapshot = starting || !media.Open;

        void Disconnect(long at)
        {
            notifications.Set(at, "disconnected");
            media.Set(at, "disconnected");
            needsSnapshot = true;
        }

        void Gone(long at, string key)
        {
            if (keys.Remove(key)) round.WriteState(Media, key, "gone", at, "notify");
        }

        void Reconcile(long at, MediaSession[] sessions)
        {
            media.Set(at, null);
            needsSnapshot = false;
            var snapshot = sessions.ToDictionary(session => session.Key, Snapshot);
            // An outage can remove field baselines from the next segment. Keep identities until the next full snapshot.
            foreach (var key in keys.Except(snapshot.Keys).ToArray()) Gone(at, key);
            round.ReconcileSnapshot(Media, Media, at, snapshot, writeCoverage: false);
            keys.UnionWith(snapshot.Keys);
        }

        foreach (var item in batch?.Events ?? [])
        {
            if (item.Id <= after) continue;
            after = item.Id;
            var at = item.ObservedAt;
            if (paused && at >= end) continue;
            switch (item.Kind)
            {
                case "connected":
                    // Process death leaves no disconnect callback. Only the previous heartbeat is certain.
                    if (notifications.Open) Disconnect(Math.Min(alive, at));
                    notifications.Set(at, null);
                    foreach (var sample in item.Notifications ?? []) WriteNotification(round, at, sample);
                    // A failed read omits media. Only an explicit empty snapshot retires all sessions.
                    if (item.Media != null) Reconcile(at, item.Media);
                    else media.Set(at, "read_failed");
                    break;
                case "media_snapshot":
                    Reconcile(at, item.Media!);
                    break;
                case "disconnected":
                    Disconnect(at);
                    break;
                case "notification":
                    notifications.Set(at, null);
                    WriteNotification(round, at, item.Notification!);
                    break;
                case "media_state":
                    media.Set(at, null);
                    var session = item.Session!;
                    keys.Add(session.Key);
                    round.ReconcileSnapshot(Media, Media, at, new Dictionary<string, SnapshotState> { [session.Key] = Snapshot(session) },
                        via: "notify", keyInScope: key => key == session.Key, writeCoverage: false);
                    break;
                case "media_gone":
                    media.Set(at, null);
                    Gone(at, item.Key!);
                    break;
                case "error":
                    round.WriteCoverage(item.Scope ?? Scope, "notify", at, at, "read_failed");
                    break;
                default:
                    throw new InvalidDataException("Unknown notification listener event");
            }
            if (item.Kind != "error") alive = at;
        }

        var state = paused ? "paused" : batch!.State;
        var mediaState = state == "connected" ? batch!.MediaState ?? state : state;
        notifications.Set(end, state == "connected" ? null : state);
        media.Set(end, mediaState == "connected" ? null : mediaState);
        if (media.Open && needsSnapshot && batch?.CurrentMedia is { } current) Reconcile(end, current);
        if (notifications.Open) alive = end;
        var next = new NotificationCursor(after, alive, round.RunId, notifications.Open, notifications.Reason,
            media.Open, media.Reason, keys);
        round.SetProgress(Scope, JsonSerializer.Serialize(next, NotificationJson.Default.NotificationCursor));
    }

    private static void WriteNotification(SegmentRound round, long at, NotificationSample sample) =>
        round.WriteEvent(Scope, at, new Dictionary<string, object?>
        {
            ["occurred_at"] = sample.OccurredAt, ["event_kind"] = sample.EventKind, ["notification_key"] = sample.Key,
            ["package_name"] = sample.PackageName, ["channel_id"] = sample.ChannelId, ["category"] = sample.Category,
            ["group_key"] = sample.GroupKey, ["is_ongoing"] = sample.IsOngoing ? 1 : 0,
            ["is_group_summary"] = sample.IsGroupSummary ? 1 : 0, ["remove_reason"] = sample.RemoveReason
        }, eventAtUtcMs: sample.OccurredAt);

    private static SnapshotState Snapshot(MediaSession session)
    {
        var values = new Dictionary<string, object?>
        {
            ["package_name"] = session.PackageName, ["state"] = session.State, ["speed"] = session.Speed,
            ["position_ms"] = session.PositionMs, ["title"] = session.Title ?? "", ["artist"] = session.Artist ?? "",
            ["album"] = session.Album ?? "", ["duration_ms"] = session.DurationMs
        };
        return new(values, Cleared: values.Where(p => p.Value == null).Select(p => p.Key).ToArray());
    }
}
