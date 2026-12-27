using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Query;

internal static class VRChatQueryChecks
{
    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-vrchat-query-");
        try
        {
            await CheckVRChat(new Store(temp.FullName));
            Console.WriteLine("PASS: VRChat launches, rooms, players, points, day boundaries and source filtering");
        }
        finally { DeleteFixture(temp); }

        static async Task<string> Query(Store target, params string[] args)
        {
            using var buffer = new StringWriter();
            var result = await Commands.Create(null, buffer).Parse(["--store", target.Root, .. args])
                .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
            Equal(0, result, args[0]);
            return buffer.ToString();
        }

        static async Task<JsonElement[]> Lines(Store target, params string[] args) =>
            (await Query(target, args)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonElement.Parse(line)).ToArray();

        static async Task CheckVRChat(Store store)
        {
            const string a = "wrld_one:1", b = "wrld_two:2", c = "wrld_two:3";
            var day = QueryRange.Parse("2026-06-15", "2026-06-15", "Asia/Shanghai");
            var t = day.From;
            var observed = t + 600_000;
            var schema = VRChatSchema.Schema;
            var withoutUser = schema with
            {
                Kinds = schema.Kinds.Select(k => k.Name != "launch" ? k : k with
                {
                    Fields = k.Fields.Where(f => f.Name is not ("user_id" or "user_name")).ToArray()
                }).ToArray()
            };
            var refs = new Dictionary<string, string>();
            var tied = new List<string>();
            string Write(bool replay)
            {
                using var writer = new SegmentStreamWriter(store.Root, replay ? withoutUser : schema, "fixture", clockUtcMs: () => observed);
                void Remember(string label, long seq)
                {
                    if (!replay || label == "last") refs[label] = $"vrchat/{writer.StreamId}/{seq}";
                }
                writer.Run(r =>
                {
                    string key = "game";
                    long Line(int line, long offset, string kind, string location, string? name = null, string? id = null,
                        string? content = null, long? readAt = null) =>
                        r.WriteEvent("event", readAt ?? observed, Fields(("launch", key), ("line", line), ("kind", kind),
                            ("logged_at", t + offset), ("location", location), ("player_name", name), ("player_id", id), ("content", content)));
                    Remember("start", r.WriteState("launch", key, "set", observed, "replay", Fields(("started_at", t - 5000))));
                    if (!replay)
                        r.WriteState("launch", key, "set", observed, "replay", Fields(("user_id", "me"), ("user_name", "Me"),
                            ("mode", "desktop"), ("environment_json", """{"VRChat Build":"test"}""")));
                    Remember("a", Line(1, -4000, "joining", a, content: """{"world_name":"First"}"""));
                    Line(2, -3000, "entered", a);
                    Line(3, -3000, "player_joined", a, "Me", "me");
                    Remember("friend", Line(4, -2000, "player_joined", a, "Friend", "other"));
                    var notice = Line(5, 0, "notification", a, "Friend", "other",
                        """{"action":"received","type":"invite","message":"hello","details":[{"note":"Needle"}]}""",
                        readAt: replay ? observed : observed + 10000);
                    if (replay) refs["notice"] = $"vrchat/{writer.StreamId}/{notice}";
                    Line(6, 1000, "destination", b);
                    Line(7, 1000, "destination", b);
                    // Reverse insertion order at a shared timestamp. Log line numbers determine room membership.
                    Remember("b", Line(10, 2000, "joining", b));
                    Remember("leave", Line(9, 2000, "player_left", a, "Renamed", "other"));
                    Remember("left", Line(8, 2000, "left_room", a));
                    Line(11, 3000, "player_joined", b, "Guest");
                    Line(12, 4000, "player_left", b, "Guest");
                    Line(13, 5000, "player_joined", b, "Guest");
                    Remember("c", Line(14, 7000, "joining", c));
                    var tie = Line(15, 8000, "player_joined", c, "Friend", "other", readAt: t + 620_000);
                    tied.Add($"vrchat/{writer.StreamId}/{tie}");
                    Remember("quit", r.WriteState("launch", key, "set", observed, "replay", Fields(("quit_at", t + 10000))));
                    if (replay)
                    {
                        key = "anonymousLaunch";
                        r.WriteState("launch", key, "set", observed, "replay", Fields(("started_at", t + 12000)));
                        Line(1, 13000, "joining", a);
                        Line(2, 14000, "player_joined", a, "Me", "me");
                        Remember("last", Line(3, 16000, "future_kind", a, "Me"));
                        r.WriteState("launch", "empty", "set", observed, "import", Fields(("started_at", t + 20000), ("device_inferred", 1)));
                    }
                    return r.WriteState("source_file", "game", "set", observed, "replay", Fields(("kind", "closed")));
                });
                return writer.CurrentPath;
            }
            Write(false);
            File.Delete(store.SegmentPointerFile("facts", "vrchat"));
            observed += 5000;
            Write(true);

            var log = VRChatQuery.Read(store, new(day.Zone, t, t + 1000)).Single();
            Check(log.Launch is { Start: var launchStart, Value.Key: "game" } && launchStart == t &&
                log.Launch.Value.StartedAt == t - 5000 && log.Launch.Stamp?.Ref.ToString() == refs["start"] &&
                log.Rooms.Single().Value.Device == log.Device && log.Points.Single().Stamp?.Ref.ToString() == refs["notice"],
                "one log connects the clipped game, room and original notification");
            var room = VRChatQuery.Rooms(store, new(day.Zone, t, t + 1000)).Single();
            var guest = room.Value.Players.Single();
            Check(room.Start == t && room.End == t + 1000 && room.Value is { Launch: "game", WorldName: "First", Instance: a } &&
                room.Value.EnteredAt == t - 3000 && room.Stamp?.At == t + 600_000 && room.Stamp.Ref.ToString() == refs["a"] &&
                room.Value.EndRef?.ToString() == refs["left"], "clipped query room retains original entry and endpoint evidence");
            Check(guest.Start == t && guest.End == t + 1000 && guest.Value.Id == "other" &&
                guest.Stamp?.Ref.ToString() == refs["friend"] && guest.Value.EndRef?.ToString() == refs["leave"],
                "clipped query player retains departure after left_room");

            string[] dates = ["--from", "2026-06-14", "--to", "2026-06-15", "--time-zone", day.Zone.Id];
            var all = await Lines(store, ["events", .. dates]);
            JsonElement Data(JsonElement entry) => entry.GetProperty("data");
            var game = all.Where(e => Text(Data(e), "launch") == "game").ToArray();
            var launch = game.Single(e => Text(e, "kind") == "launch");
            Check(Text(launch, "ref") == refs["start"] && Text(Data(launch), "end_ref") == refs["quit"] &&
                At(launch, "observed_at") == t + 600_000 && Text(Data(launch), "build") == "test" &&
                Text(launch, "summary") == "VRChat desktop", "earliest launch, sparse metadata, observation and quit");
            var rooms = await Lines(store, ["events", .. dates, "--kind", "room"]);
            Check(rooms.Length == 4 && rooms.All(e => Text(e, "kind") == "room"), "rooms only, no stream duplicates or midnight split");
            Check(At(rooms[0], "at") == t - 4000 && At(rooms[0], "end") == t + 2000 &&
                Text(rooms[0], "ref") == refs["a"] && Text(Data(rooms[0]), "end_ref") == refs["left"] &&
                At(Data(rooms[0]), "entered_at") == t - 3000 && Text(rooms[0], "summary") == "First", "room transition and refs");
            Check(Text(rooms[1], "ref") == refs["b"] && Text(Data(rooms[1]), "end_ref") == refs["c"] &&
                At(rooms[1], "end") == t + 7000 && Text(rooms[1], "summary") == "wrld_two" &&
                Text(Data(rooms[1]), "entered_at") == null, "next joining closes room without left_room");
            var players = game.Where(e => Text(e, "kind") == "player").ToArray();
            Check(players.Length == 4 && players.All(e => Text(Data(e), "player_id") != "me") &&
                rooms.Take(3).All(e => Data(e).GetProperty("players").GetInt32() == 1), "self excluded and reentries counted once");
            Check(Text(players[0], "ref") == refs["friend"] && Text(Data(players[0]), "end_ref") == refs["leave"] &&
                At(players[0], "end") == t + 2000, "post-left_room departure by ID");
            Check(At(players[1], "end") == t + 4000 && At(players[2], "end") == t + 7000, "pair by name without ID");
            Equal(tied.Order(StringComparer.Ordinal).First(), Text(players[3], "ref"), "same observation time uses smaller stream ID");
            foreach (var entry in new[] { launch, rooms[2], players[3] })
                Check(At(entry, "end") == t + 10000 && Text(Data(entry), "end_ref") == refs["quit"], "quit ends final spans");
            var anonymousLaunch = all.Where(e => Text(Data(e), "launch") == "anonymousLaunch").ToArray();
            Check(anonymousLaunch.Length == 4 && Text(anonymousLaunch[3], "summary") == "future_kind Me" &&
                Text(Data(anonymousLaunch[2]), "player_id") == "me", "launch without user ID retains self, unknown points emitted");
            foreach (var entry in anonymousLaunch.Take(3))
                Check(At(entry, "end") == t + 16000 && Text(Data(entry), "end_ref") == refs["last"] &&
                    (Text(entry, "kind") == "player" || Data(entry).GetProperty("end_estimated").GetBoolean()), "estimated end from final line");
            var future = await Lines(store, "events", "--from", day.Format(t + 16000), "--to", day.Format(t + 16001), "--kind", "future_kind");
            Check(future.Length == 1 && Text(future[0], "ref") == refs["last"], "final point survives when the launch ends at the lower bound");
            var empty = all.Single(e => Text(Data(e), "launch") == "empty");
            Check(At(empty, "at") == At(empty, "end") && Data(empty).GetProperty("end_estimated").GetBoolean(), "empty log");
            Check(Data(empty).GetProperty("estimated").GetBoolean() && !Data(launch).TryGetProperty("estimated", out _), "a launch inferred by an import");
            var point = (await Lines(store, ["events", .. dates, "--match", "needle"])).Single();
            Equal(refs["notice"], Text(point, "ref"), "earliest event independent of earliest launch");
            Check(Text(point, "summary") == "received invite from Friend: hello" && Text(Data(point), "world_name") == "First" &&
                game.Length == 9, "nested content, room context and no structural points");
            var clipped = (await Lines(store, "events", "--kind", "room", "--from", day.Format(t), "--to", day.Format(t + 1000))).Single();
            var alone = (await Lines(store, "events", "--kind", "room", "--from", day.Format(t - 4000), "--to", day.Format(t - 2500))).Single();
            Check(Data(clipped).GetProperty("players").GetInt32() == 1 && Data(alone).GetProperty("players").GetInt32() == 0,
                "a room counts only players met inside the range");
            Check(At(clipped, "at") == t && At(clipped, "end") == t + 1000 && Text(clipped, "ref") == refs["a"], "both bounds inside room");

            var overview = await Lines(store, ["overview", .. dates]);
            Equal(2, overview.Length, "VRChat-only device days");
            foreach (var row in overview)
            {
                var date = Text(row, "date")!;
                var daily = JsonElement.Parse(await Query(store, "day", "--date", date, "--time-zone", day.Zone.Id));
                var device = Rows(daily, "devices").Single();
                var vr = device.GetProperty("vrchat");
                var dayRooms = Rows(vr, "rooms");
                var sameDay = await Lines(store, "events", "--from", date, "--to", date, "--time-zone", day.Zone.Id, "--kind", "room");
                Check(!(device.TryGetProperty("rows", out var rest) && rest.GetProperty("vrchat").EnumerateObject()
                        .Any(p => p.Name.StartsWith("launch.") || p.Name.StartsWith("event."))) && sameDay.Length == dayRooms.Length,
                    "day and events room count; tables the reader reads are not counted as rows");
                var firstRoom = dayRooms.Single(r => Text(r, "ref") == refs["a"]);
                var gameSpan = Rows(vr, "launches").Single(l => Text(l, "ref") == refs["start"]);
                Equal(2000L, Rows(firstRoom, "players").Single().GetProperty("together_ms").GetInt64(), "split together time");
                var first = date == "2026-06-14";
                Check(At(gameSpan, "start") == (first ? t - 5000 : t) && At(gameSpan, "end") == (first ? t : t + 10000),
                    "launch split at local midnight");
                Check(At(firstRoom, "start") == (first ? t - 4000 : t) && At(firstRoom, "end") == (first ? t : t + 2000),
                    "room split at local midnight");
                if (!first)
                    Check(Rows(dayRooms.Single(r => Text(r, "ref") == refs["b"]), "players").Single().GetProperty("together_ms").GetInt64() == 3000 &&
                        vr.GetProperty("events").GetProperty("notification").GetInt32() == 1, "sum reentries and count points");
                var totals = row.GetProperty("vrchat");
                Check(totals.GetProperty("launches").GetInt32() == (first ? 1 : 3) && totals.GetProperty("game_ms").GetInt64() == (first ? 5000 : 14000) &&
                    totals.GetProperty("rooms").GetInt32() == (first ? 1 : 4) && totals.GetProperty("room_ms").GetInt64() == (first ? 4000 : 13000) &&
                    totals.GetProperty("worlds").GetInt32() == (first ? 1 : 2) && totals.GetProperty("players").GetInt32() == (first ? 1 : 3),
                    "overview clipped durations, unique worlds and players");
            }

            using (var writer = new SegmentStreamWriter(store.Root, schema, "fixture", clockUtcMs: () => observed))
                writer.Run(r =>
                {
                    long Visit(string key, long start, long end)
                    {
                        r.WriteState("launch", key, "set", observed, "replay", Fields(("started_at", start)));
                        long Line(int line, string kind, long at) => r.WriteEvent("event", observed, Fields(("launch", key),
                            ("line", line), ("kind", kind), ("logged_at", at), ("location", a), ("player_name", "Guest")));
                        Line(1, "joining", start);
                        Line(2, "player_joined", end);
                        return Line(3, "left_room", end);
                    }
                    Visit("instant", t + 30000, t + 30000);
                    return Visit("last-second", t + 40000, t + 50000);
                });
            var instant = VRChatQuery.Rooms(store, new(day.Zone, t + 30000, t + 30001)).Single();
            Check(instant.Start == instant.End && instant.Value.Players.Single().End == instant.Start &&
                !VRChatQuery.Rooms(store, new(day.Zone, t + 29999, t + 30000)).Any(), "instant transitions use half-open query bounds");
            var transitions = await Lines(store, "events", "--from", day.Format(t + 30000), "--to", day.Format(t + 30001));
            Check(transitions.Select(e => Text(e, "kind")).Order().SequenceEqual(["launch", "player", "room"]) &&
                transitions.All(e => At(e, "at") == At(e, "end")), "same-second launch, room and player survive in events");
            var dateView = JsonElement.Parse(await Query(store, "day", "--date", "2026-06-15", "--time-zone", day.Zone.Id));
            var visits = Rows(Rows(dateView, "devices").Single().GetProperty("vrchat"), "rooms");
            foreach (var start in new[] { t + 30000, t + 40000 })
            {
                var visit = visits.Single(r => At(r, "start") == start);
                Check(Rows(visit, "players") is [var player] && Text(player, "player_name") == "Guest" &&
                    player.GetProperty("together_ms").GetInt64() == 0, "day keeps the player who joined in the last second");
            }
            var instantTotals = (await Lines(store, "overview", "--from", day.Format(t + 30000), "--to", day.Format(t + 30001))).Single();
            Equal(1, instantTotals.GetProperty("vrchat").GetProperty("players").GetInt32(), "overview counts same-second guests");
        }

        static Dictionary<string, object?> Fields(params (string Name, object? Value)[] fields) => fields.ToDictionary(p => p.Name, p => p.Value);
        static JsonElement[] Rows(JsonElement row, string field) => row.GetProperty(field).EnumerateArray().ToArray();
        static string? Text(JsonElement row, string field) => row.GetProperty(field).GetString();
        static long At(JsonElement row, string field) => DateTimeOffset.Parse(Text(row, field)!, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
        static void Equal<T>(T expected, T actual, string message) => Check(Equals(expected, actual), $"{message}: expected {expected}, got {actual}");
    }
}
