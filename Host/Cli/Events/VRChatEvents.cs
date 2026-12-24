using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class VRChatEvents
{
    internal static void Read(IReadOnlyList<FactStream> streams, EventSink events)
    {
        foreach (var log in VRChatQuery.Read(events.Facts.Key, streams, events.Range, includePoints: events.Emits("vrchat")))
        {
            if (log.Launch is { } game)
            {
                if (events.NeedsIdleFacts && game.Value is { Mode: "vr", ModeRef: not null })
                    events.Accompanying.Add(AccompanyingFact.InVR(game));
                if (events.Emits("vrchat") && events.Wants("launch")) EmitLaunch(events, game);
            }
            if (!events.Emits("vrchat")) continue;
            foreach (var point in log.Points) EmitPoint(events, point);
            foreach (var room in log.Rooms) EmitRoom(events, room);
        }
    }

    private static void EmitLaunch(EventSink events, Interval<VRChatQuery.Launch> game)
    {
        var (start, end, launch, stamp) = game;
        var data = new JsonObject
        {
            ["launch"] = launch.Key, ["mode"] = launch.Mode, ["hmd_model"] = launch.Headset,
            ["user_id"] = launch.UserId, ["user_name"] = launch.UserName, ["build"] = launch.Build,
            ["end_estimated"] = launch.EndEstimated, ["end_ref"] = launch.EndRef?.ToString()
        };
        if (launch.Estimated) data["estimated"] = true;
        events.Add("vrchat", "launch", start, launch.Mode == null ? "VRChat" : $"VRChat {launch.Mode}", stamp, data, end);
    }

    private static void EmitRoom(EventSink events, Interval<VRChatQuery.Room> visit)
    {
        var (start, end, room, stamp) = visit;
        if (events.Wants("room"))
            events.Add("vrchat", "room", start, room.WorldName ?? room.WorldId, stamp, new()
            {
                ["launch"] = room.Launch, ["world_id"] = room.WorldId, ["world_name"] = room.WorldName,
                ["instance"] = room.Instance, ["entered_at"] = room.EnteredAt is long at ? events.Range.Format(at) : null,
                ["players"] = room.Players.DistinctBy(p => p.Value.Id ?? p.Value.Name).Count(),
                ["end_estimated"] = room.EndEstimated, ["end_ref"] = room.EndRef?.ToString()
            }, end);
        if (!events.Wants("player")) return;
        foreach (var (joined, left, player, observation) in room.Players)
            events.Add("vrchat", "player", joined, $"{player.Name} — {room.WorldName ?? room.WorldId}", observation, new()
            {
                ["launch"] = room.Launch, ["player_id"] = player.Id, ["player_name"] = player.Name,
                ["world_name"] = room.WorldName, ["instance"] = room.Instance, ["end_ref"] = player.EndRef?.ToString()
            }, left);
    }

    private static void EmitPoint(EventSink events, Event<VRChatQuery.Point> point)
    {
        var (at, entry, stamp) = point;
        var kind = entry.Kind;
        if (!events.Wants(kind)) return;
        var content = entry.Parse();
        string? Field(string key) => content?[key]?.GetValue<string>();
        var name = entry.Name;
        var summary = kind switch
        {
            "avatar_changed" => $"{name} → {Field("avatar")}",
            "notification" => $"{Field("action")} {Field("type")}" + (name == null ? "" : $" from {name}") +
                (Field("message") is { Length: > 0 } message ? $": {message}" : ""),
            "video" => Field("url") + (name == null ? "" : $" by {name}"),
            "video_error" or "join_failed" or "moderation" => Field("message"),
            "screenshot" => Field("path"),
            "microphone" => Field("device"),
            _ => name == null ? kind : $"{kind} {name}"
        };
        events.Add("vrchat", kind, at, summary, stamp, new()
        {
            ["launch"] = entry.Launch, ["line"] = entry.Line, ["player_id"] = entry.Id, ["player_name"] = name,
            ["instance"] = entry.Location, ["world_name"] = entry.WorldName, ["content"] = content
        });
    }
}
