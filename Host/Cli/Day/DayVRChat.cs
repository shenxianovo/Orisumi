using Orisumi.Capture.Segments;
using Orisumi.Query;

namespace Orisumi.Cli;

internal sealed record VRChatSpan(long Start, long End, FactRef Ref, FactRef? EndRef, bool EndEstimated)
{
    internal IEnumerable<(DayDevice Device, VRChatSpan Span)> Split(DeviceDays days)
    {
        var start = Start;
        do
        {
            var device = days.At(start);
            var end = Math.Min(End, device.Day.To);
            yield return (device, this with { Start = start, End = end });
            start = end;
        } while (start < End);
    }
}

internal sealed record VRChatLaunch(VRChatSpan Span, bool Estimated, string? Mode, string? UserName, string? Build);
internal sealed record VRChatRoom(VRChatSpan Span, string? WorldId, string? WorldName, string? Instance, VRChatPlayer[] Players);
internal sealed record VRChatPlayer(string? Id, string? Name, long TogetherMs, FactRef Ref);

internal sealed class VRChatDay
{
    internal List<VRChatLaunch> Launches { get; } = [];
    internal List<VRChatRoom> Rooms { get; } = [];
    internal Dictionary<string, int> Events { get; } = [];
    internal bool HasData => Launches.Count > 0 || Rooms.Count > 0 || Events.Count > 0;
}

internal static class DayVRChat
{
    internal static void Read(IReadOnlyList<FactStream> streams, DeviceDays days)
    {
        foreach (var log in VRChatQuery.Read(days.Facts.Key, streams, days.Range))
        {
            if (log.Launch is { } game)
            {
                var (start, end, launch, stamp) = game;
                if (days.NeedsIdleFacts && launch is { Mode: "vr", ModeRef: not null })
                    days.Accompany(AccompanyingFact.InVR(game));
                var span = new VRChatSpan(start, end, stamp!.Ref, launch.EndRef, launch.EndEstimated);
                foreach (var (device, part) in span.Split(days))
                    device.VRChat.Launches.Add(new(part, launch.Estimated, launch.Mode, launch.UserName, launch.Build));
            }
            foreach (var (at, point, _) in log.Points)
            {
                var counts = days.At(at).VRChat.Events;
                counts[point.Kind] = counts.GetValueOrDefault(point.Kind) + 1;
            }
            foreach (var room in log.Rooms) AddRoom(days, room);
        }
    }

    private static void AddRoom(DeviceDays days, Interval<VRChatQuery.Room> visit)
    {
        var (start, end, room, stamp) = visit;
        var span = new VRChatSpan(start, end, stamp!.Ref, room.EndRef, room.EndEstimated);
        foreach (var (device, part) in span.Split(days))
        {
            var players = new Dictionary<string, VRChatPlayer>();
            foreach (var (joined, left, player, observation) in room.Players)
            {
                // The log can record a join immediately before leaving in the same second.
                long duration;
                if (joined == end && device.Day.Contains(joined)) duration = 0;
                else if (VRChatQuery.Clip(joined, left, part.Start, part.End) is { } together)
                    duration = together.End - together.Start;
                else continue;
                var key = player.Id ?? player.Name!;
                if (players.TryGetValue(key, out var prior))
                    players[key] = prior with { TogetherMs = prior.TogetherMs + duration };
                else players.Add(key, new(player.Id, player.Name, duration, observation!.Ref));
            }
            device.VRChat.Rooms.Add(new(part, room.WorldId, room.WorldName, room.Instance,
                players.Values.OrderByDescending(p => p.TogetherMs).ToArray()));
        }
    }
}
