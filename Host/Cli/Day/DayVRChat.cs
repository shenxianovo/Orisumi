using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;

namespace Orisumi.Cli.Day;

internal sealed record VRChatSpan(long Start, long End, FactRef Ref, FactRef? EndRef, bool EndEstimated)
{
    // A log with only its start, or two transitions in one second, still records an occurrence.
    internal VRChatSpan? Clip(QueryRange range) => Clip(range.From, range.To);

    internal VRChatSpan? Clip(long from, long to)
    {
        if (Start == End) return from <= Start && Start < to ? this : null;
        var start = Math.Max(Start, from);
        var end = Math.Min(End, to);
        return start < end ? this with { Start = start, End = end } : null;
    }

    internal IEnumerable<(VRChatDay Day, VRChatSpan Span)> Split(DeviceDays days)
    {
        var start = Start;
        do
        {
            var device = days.At(start);
            var end = Math.Min(End, device.Day.To);
            yield return (device.VRChat, this with { Start = start, End = end });
            start = end;
        } while (start < End);
    }
}

internal sealed record VRChatLaunch(VRChatSpan Span, string? Mode, string? UserName, string? Build);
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
    private sealed record Boundary(long At, FactRef? Ref, bool Estimated = false)
    {
        internal VRChatSpan From(long start, FactStamp stamp) => new(start, At, stamp.Ref, Ref, Estimated);
    }

    private sealed class Launch(string key, long start, FactStamp stamp)
    {
        internal string Key => key;
        internal long Start => start;
        internal FactStamp Stamp => stamp;
        internal string? Mode, Headset, UserId, UserName, Build;
        internal FactRef? ModeRef;
        internal Boundary? Quit;
        internal Dictionary<long, Entry> Lines { get; } = [];
    }

    private sealed record Entry(long Line, string Kind, long At, string? Id, string? Name, string? Location,
        string? Content, FactStamp Stamp)
    {
        internal string? PlayerKey => Id ?? Name;
        internal Boundary End => new(At, Stamp.Ref);
        internal JsonNode? Parse() => Content == null ? null : JsonNode.Parse(Content);
    }

    internal static void Read(string source, IReadOnlyList<FactStream> streams, DeviceDays days)
    {
        // On equal observation times the first stream wins, for both launches and individual lines.
        var ordered = streams.OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();
        var launches = new Dictionary<string, Launch>();
        foreach (var stream in ordered)
        foreach (var launch in ReadLaunches(source, stream))
            if (!launches.TryGetValue(launch.Key, out var prior) || launch.Stamp.At < prior.Stamp.At)
                launches[launch.Key] = launch;

        var selected = launches.Values.Where(l => l.Start < days.Range.To && (l.Quit == null || l.Quit.At >= days.Range.From))
            .OrderBy(l => l.Key, StringComparer.Ordinal).ToArray();
        if (selected.Length == 0) return;

        // Restrict by log, never by logged_at. A room may straddle either query bound.
        var keys = new JsonArray(selected.Select(l => (JsonNode?)l.Key).ToArray()).ToJsonString();
        foreach (var stream in ordered)
        foreach (var path in stream.Paths)
        {
            using var db = SegmentDb.Open(path);
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT launch,line,kind,logged_at,player_id,player_name,location,content,at,seq
                FROM event WHERE launch IN (SELECT value FROM json_each($keys))
                """;
            cmd.Parameters.AddWithValue("$keys", keys);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var lines = launches[r.GetString(0)].Lines;
                var line = r.GetInt64(1);
                var observed = r.GetInt64(8);
                if (lines.TryGetValue(line, out var prior) && prior.Stamp.At <= observed) continue;
                lines[line] = new(line, r.GetString(2), r.GetInt64(3), r.Text(4), r.Text(5), r.Text(6), r.Text(7),
                    new(observed, new(source, stream.Id, r.GetInt64(9))));
            }
        }
        foreach (var launch in selected) ReadLog(source, days, launch);
    }

    private static IEnumerable<Launch> ReadLaunches(string source, FactStream stream)
    {
        var launches = new Dictionary<string, Launch>();
        foreach (var path in stream.Paths)
        {
            using var db = SegmentDb.Open(path);
            var columns = SegmentDb.Columns(db, "launch");
            string Field(string name) => columns.ContainsKey(name) ? name : "NULL";
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"""
                SELECT key,seq,at,op,{Field("started_at")},{Field("quit_at")},{Field("mode")},{Field("hmd_model")},
                    {Field("user_id")},{Field("user_name")},{Field("environment_json")}
                FROM launch ORDER BY seq
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var key = r.GetString(0);
                var address = new FactRef(source, stream.Id, r.GetInt64(1));
                if (!launches.TryGetValue(key, out var launch))
                {
                    if (r.Number(4) is not long start) continue;
                    launches.Add(key, launch = new(key, start, new(r.GetInt64(2), address)));
                }
                else if (r.GetString(3) == "carry") continue;
                if (r.Number(5) is long quit) launch.Quit = new(quit, address);
                if (r.Text(6) is { } mode) (launch.Mode, launch.ModeRef) = (mode, address);
                launch.Headset = r.Text(7) ?? launch.Headset;
                launch.UserId = r.Text(8) ?? launch.UserId;
                launch.UserName = r.Text(9) ?? launch.UserName;
                if (r.Text(10) is { } environment)
                    launch.Build = JsonNode.Parse(environment)?["VRChat Build"]?.GetValue<string>();
            }
        }
        return launches.Values;
    }

    private sealed class Player(Entry joined)
    {
        internal Entry Joined => joined;
        internal Boundary? Left;
        internal VRChatSpan Span(Boundary roomEnd) => (Left ?? roomEnd).From(joined.At, joined.Stamp);
    }

    private sealed class Room(Entry joining, Boundary end)
    {
        internal Entry Joining => joining;
        internal string? Name { get; } = joining.Parse()?["world_name"]?.GetValue<string>();
        internal string? WorldId { get; } = joining.Location?.Split(':', 2)[0];
        internal long? Entered;
        internal Boundary End = end;
        internal List<Player> Players { get; } = [];
        private readonly Dictionary<string, Player> present = [];

        internal void Join(Entry entry)
        {
            if (entry.PlayerKey is not { } key) return;
            var player = new Player(entry);
            if (present.TryAdd(key, player)) Players.Add(player);
        }

        internal void Leave(Entry entry)
        {
            if (entry.PlayerKey is { } key && present.Remove(key, out var player)) player.Left = entry.End;
        }
    }

    private static void ReadLog(string source, DeviceDays days, Launch launch)
    {
        var lines = launch.Lines.Values.OrderBy(e => e.Line).ToArray();
        var last = lines.LastOrDefault();
        var end = launch.Quit ?? new(last?.At ?? launch.Start, last?.Stamp.Ref, true);
        var events = days.Events;
        if (end.From(launch.Start, launch.Stamp).Clip(days.Range) is { } span)
        {
            if (days.NeedsIdleFacts && launch is { Mode: "vr", ModeRef: { } mode })
                days.Accompany(launch.Start, span.End, "in_vr", mode);
            if (events == null)
                foreach (var (day, part) in span.Split(days))
                    day.Launches.Add(new(part, launch.Mode, launch.UserName, launch.Build));
            else if (events.Wants("launch"))
                events.Add(source, "launch", span.Start, launch.Mode == null ? "VRChat" : $"VRChat {launch.Mode}",
                    launch.Stamp, new()
                    {
                        ["launch"] = launch.Key, ["mode"] = launch.Mode, ["hmd_model"] = launch.Headset,
                        ["user_id"] = launch.UserId, ["user_name"] = launch.UserName, ["build"] = launch.Build,
                        ["end_estimated"] = end.Estimated, ["end_ref"] = end.Ref?.ToString()
                    }, span.End);
        }

        var rooms = new List<Room>();
        Room? current = null, previous = null;
        foreach (var entry in lines)
        {
            switch (entry.Kind)
            {
                case "destination": break;
                case "joining":
                    if (current != null) current.End = entry.End;
                    rooms.Add(current = new(entry, end));
                    break;
                case "entered":
                    current?.Entered ??= entry.At;
                    break;
                case "left_room":
                    if (current != null) current.End = entry.End;
                    previous = current;
                    current = null;
                    break;
                case "player_joined":
                    if (launch.UserId == null || entry.Id != launch.UserId) current?.Join(entry);
                    break;
                case "player_left":
                    // OnLeftRoom precedes the individual departures, sometimes in the same second.
                    var room = current ?? previous;
                    if (entry.Location != null && entry.Location != room?.Joining.Location && entry.Location == previous?.Joining.Location)
                        room = previous;
                    room?.Leave(entry);
                    break;
                default:
                    Point(source, days, launch.Key, current?.Name, entry);
                    break;
            }
        }
        foreach (var room in rooms) EmitRoom(source, days, launch.Key, room);
    }

    private static void EmitRoom(string source, DeviceDays days, string launch, Room room)
    {
        var joining = room.Joining;
        if (room.End.From(joining.At, joining.Stamp).Clip(days.Range) is not { } span) return;
        if (days.Events is not { } events)
        {
            foreach (var (day, part) in span.Split(days))
            {
                var players = new Dictionary<string, VRChatPlayer>();
                foreach (var player in room.Players)
                {
                    var joined = player.Joined;
                    if (player.Span(room.End).Clip(part.Start, part.End) is not { } together) continue;
                    var duration = together.End - together.Start;
                    var key = joined.PlayerKey!;
                    if (players.TryGetValue(key, out var prior))
                        players[key] = prior with { TogetherMs = prior.TogetherMs + duration };
                    else players.Add(key, new(joined.Id, joined.Name, duration, joined.Stamp.Ref));
                }
                day.Rooms.Add(new(part, room.WorldId, room.Name, joining.Location,
                    players.Values.OrderByDescending(p => p.TogetherMs).ToArray()));
            }
            return;
        }

        if (events.Wants("room"))
            events.Add(source, "room", span.Start, room.Name ?? room.WorldId, joining.Stamp, new()
            {
                ["launch"] = launch, ["world_id"] = room.WorldId, ["world_name"] = room.Name,
                ["instance"] = joining.Location, ["entered_at"] = room.Entered is long at ? days.Range.Format(at) : null,
                ["players"] = room.Players.DistinctBy(p => p.Joined.PlayerKey).Count(),
                ["end_estimated"] = span.EndEstimated, ["end_ref"] = span.EndRef?.ToString()
            }, span.End);
        if (!events.Wants("player")) return;
        foreach (var player in room.Players)
        {
            var joined = player.Joined;
            if (player.Span(room.End).Clip(days.Range) is not { } together) continue;
            events.Add(source, "player", together.Start, $"{joined.Name} — {room.Name ?? room.WorldId}", joined.Stamp, new()
            {
                ["launch"] = launch, ["player_id"] = joined.Id, ["player_name"] = joined.Name,
                ["world_name"] = room.Name, ["instance"] = joining.Location, ["end_ref"] = together.EndRef?.ToString()
            }, together.End);
        }
    }

    private static void Point(string source, DeviceDays days, string launch, string? world, Entry entry)
    {
        if (!days.Range.Contains(entry.At)) return;
        var kind = entry.Kind;
        if (days.Events is not { } events)
        {
            var counts = days.At(entry.At).VRChat.Events;
            counts[kind] = counts.GetValueOrDefault(kind) + 1;
            return;
        }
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
        events.Add(source, kind, entry.At, summary, entry.Stamp, new()
        {
            ["launch"] = launch, ["line"] = entry.Line, ["player_id"] = entry.Id, ["player_name"] = name,
            ["instance"] = entry.Location, ["world_name"] = world, ["content"] = content
        });
    }
}
