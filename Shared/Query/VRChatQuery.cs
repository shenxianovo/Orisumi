using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

public static class VRChatQuery
{
    public sealed record Room(string Device, string Launch, string? WorldId, string? WorldName, string? Instance,
        long? EnteredAt, bool EndEstimated, FactRef? EndRef, IReadOnlyList<Interval<Player>> Players);
    public sealed record Player(string? Id, string? Name, FactRef? EndRef);

    public sealed record Launch(string Key, long StartedAt, bool Estimated, string? Mode, FactRef? ModeRef,
        string? Headset, string? UserId, string? UserName, string? Build, bool EndEstimated, FactRef? EndRef);
    public sealed record Point(string Launch, string? WorldName, long Line, string Kind, string? Id, string? Name,
        string? Location, string? Content)
    {
        public JsonNode? Parse() => Content == null ? null : JsonNode.Parse(Content);
    }

    // A point on the last line can be in range even when the launch ends exactly at the lower bound.
    public sealed record Log(string Device, Interval<Launch>? Launch, IReadOnlyList<Interval<Room>> Rooms, IReadOnlyList<Event<Point>> Points);

    public static IEnumerable<Interval<Room>> Rooms(Store store, QueryRange range) =>
        Read(store, range, includePoints: false).SelectMany(log => log.Rooms);

    public static IEnumerable<Log> Read(Store store, QueryRange range, bool includePoints = true)
    {
        if (range.From >= range.To) yield break;
        foreach (var device in FactDevice.Read(store, ["vrchat"]))
        foreach (var log in Read(device.Key, device.Sources["vrchat"], range, includePoints))
            yield return log;
    }

    // A log with only its start, or two transitions in one second, still records an occurrence.
    internal static (long Start, long End)? Clip(long start, long end, long from, long to)
    {
        if (start == end) return from <= start && start < to ? (start, end) : null;
        start = Math.Max(start, from);
        end = Math.Min(end, to);
        return start < end ? (start, end) : null;
    }

    private sealed record Boundary(long At, FactRef? Ref, bool Estimated = false);

    // Estimated: imported account history does not say which machine ran the game, so the import inferred this PC from its foreground.
    private sealed class LaunchState(string key, long start, bool estimated, FactStamp stamp)
    {
        internal string Key => key;
        internal bool Estimated => estimated;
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
    }

    internal static IEnumerable<Log> Read(string device, IReadOnlyList<FactStream> streams, QueryRange range,
        bool includePoints = true)
    {
        // On equal observation times the first stream wins, for both launches and individual lines.
        var ordered = streams.OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();
        var launches = new Dictionary<string, LaunchState>();
        foreach (var stream in ordered)
        foreach (var launch in ReadLaunches(stream))
            if (!launches.TryGetValue(launch.Key, out var prior) || launch.Stamp.At < prior.Stamp.At)
                launches[launch.Key] = launch;

        var selected = launches.Values.Where(l => l.Start < range.To && (l.Quit == null || l.Quit.At >= range.From))
            .OrderBy(l => l.Key, StringComparer.Ordinal).ToArray();
        if (selected.Length == 0) yield break;

        // Restrict by log, never by logged_at. A room may straddle either query bound.
        var keys = new JsonArray(selected.Select(l => (JsonNode?)l.Key).ToArray()).ToJsonString();
        foreach (var stream in ordered)
        foreach (var path in stream.Paths)
        {
            using var db = SegmentRows.Open(path);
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
                    new(observed, new("vrchat", stream.Id, r.GetInt64(9))));
            }
        }
        foreach (var launch in selected)
        {
            var lines = launch.Lines.Values.OrderBy(e => e.Line).ToArray();
            var last = lines.LastOrDefault();
            var end = launch.Quit ?? new(last?.At ?? launch.Start, last?.Stamp.Ref, true);
            var log = Restore(device, launch, lines, end, range, includePoints);
            if (log.Launch != null || log.Points.Count > 0 || log.Rooms.Count > 0) yield return log;
        }
    }

    private static IEnumerable<LaunchState> ReadLaunches(FactStream stream)
    {
        var launches = new Dictionary<string, LaunchState>();
        foreach (var r in SegmentRows.Read(stream.Paths, """
            SELECT key,seq,at,op,started_at,quit_at,mode,hmd_model,user_id,user_name,environment_json,via LIKE 'hb:inferred-pc:%' FROM launch ORDER BY seq
            """))
        {
            var key = r.GetString(0);
            var address = new FactRef("vrchat", stream.Id, r.GetInt64(1));
            if (!launches.TryGetValue(key, out var launch))
            {
                if (r.Number(4) is not long start) continue;
                launches.Add(key, launch = new(key, start, r.Number(11) == 1, new(r.GetInt64(2), address)));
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
        return launches.Values;
    }

    private sealed class PlayerState(Entry joined)
    {
        internal Entry Joined => joined;
        internal Boundary? Left;
    }

    private sealed class RoomState(Entry joining, Boundary end)
    {
        internal string? Location => joining.Location;
        internal string? Name { get; } = joining.Content == null ? null :
            JsonNode.Parse(joining.Content)?["world_name"]?.GetValue<string>();
        internal long? Entered;
        internal Boundary End = end;
        private readonly List<PlayerState> players = [];
        private readonly Dictionary<string, PlayerState> present = [];

        internal void Join(Entry entry)
        {
            if (entry.PlayerKey is not { } key) return;
            var player = new PlayerState(entry);
            if (present.TryAdd(key, player)) players.Add(player);
        }

        internal void Leave(Entry entry)
        {
            if (entry.PlayerKey is { } key && present.Remove(key, out var player)) player.Left = entry.End;
        }

        internal Interval<Room>? Visit(string device, string launch, QueryRange range)
        {
            if (Clip(joining.At, End.At, range.From, range.To) is not { } visit) return null;
            var guests = new List<Interval<Player>>();
            foreach (var player in players)
            {
                var joined = player.Joined;
                var left = player.Left ?? End;
                if (Clip(joined.At, left.At, range.From, range.To) is { } together)
                    guests.Add(new(together.Start, together.End, new(joined.Id, joined.Name, left.Ref), joined.Stamp));
            }
            return new(visit.Start, visit.End, new(device, launch, Location?.Split(':', 2)[0], Name, Location,
                Entered, End.Estimated, End.Ref, guests), joining.Stamp);
        }
    }

    private static Log Restore(string device, LaunchState launch, Entry[] lines, Boundary end, QueryRange range, bool includePoints)
    {
        Interval<Launch>? game = null;
        if (Clip(launch.Start, end.At, range.From, range.To) is { } span)
            game = new(span.Start, span.End, new(launch.Key, launch.Start, launch.Estimated, launch.Mode, launch.ModeRef,
                launch.Headset, launch.UserId, launch.UserName, launch.Build, end.Estimated, end.Ref), launch.Stamp);

        var points = new List<Event<Point>>();
        var rooms = new List<RoomState>();
        RoomState? current = null, previous = null;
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
                    if (entry.Location != null && entry.Location != room?.Location && entry.Location == previous?.Location)
                        room = previous;
                    room?.Leave(entry);
                    break;
                default:
                    if (includePoints && range.Contains(entry.At))
                        points.Add(new(entry.At, new(launch.Key, current?.Name, entry.Line, entry.Kind, entry.Id,
                            entry.Name, entry.Location, entry.Content), entry.Stamp));
                    break;
            }
        }

        var visits = new List<Interval<Room>>();
        foreach (var room in rooms)
            if (room.Visit(device, launch.Key, range) is { } visit) visits.Add(visit);
        return new(device, game, visits, points);
    }
}
