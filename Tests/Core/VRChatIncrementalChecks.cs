using System.Text;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Collectors.VRChat;

internal static class VRChatIncrementalChecks
{
    internal static void Run()
    {
        const string first = "output_log_2026-12-10_18-40-18";
        const string second = "output_log_2026-12-11_09-12-13";
        const string alice = "usr_00000000-0000-0000-0000-000000000001";
        const string self = "usr_00000000-0000-0000-0000-000000000002";
        const string room = "wrld_00000000-0000-0000-0000-000000000001:12~region(jp)";
        const string inventory = "inv_00000000-0000-0000-0000-000000000001";
        const string url = "https://example.test/watch?v=1";
        const string notification = """<Notification from username:Alice, sender user id:""" + alice +
            """ to usr_00000000-0000-0000-0000-000000000002 of type: invite, id: not_1, created at: 12/10/2026 04:58:49 UTC, details: {{world: Meadow, note: a:b}}, type:invite, m seen:False, message: "Hello""";
        var zone = TimeZoneInfo.CreateCustomTimeZone("Fixture UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        var loggedAt = new DateTimeOffset(2026, 12, 10, 10, 40, 22, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var root = Directory.CreateTempSubdirectory("orisumi-vrchat-");
        try
        {
            var lines = new List<string>();
            void Line(string message, string level = "Debug") => lines.Add(Header(message, level));
            Line("VR Disabled");
            Line("[Authentication - \u00CC\u00CE\u00CD] Preforming post login checks for Me (x) (" + self + ")");
            Line("[UserInfoLogger] Environment Info: ");
            lines.AddRange(["    VRChat Build: 2026.4.2", "    XR Device: None", "    Extra: A: B  "]);
            Line("[UserInfoLogger] User Settings Info:"); // A timestamp also closes the preceding block.
            lines.AddRange(["General Settings:", "    OSC enabled: True", "Audio Settings:", "    Input: Mic A", ""]);
            Line("Initializing VRSDK.");
            Line("STEAMVR HMD Model: Headset A");
            Line("Initializing XR Failed. Check Editor or Player log for details.", "Error");
            Line("[Behaviour] Microphone device changing to 'Mic A'");
            Line("[Behaviour] Microphone device changing to 'Mic A'");
            Line("[Behaviour] Entering Room: Meadow");
            Line("[Behaviour] Destination requested: " + room);
            Line("[Behaviour] Destination set: " + room);
            Line("[Behaviour] Joining " + room);
            Line("[Behaviour] Joining or Creating Room: Meadow");
            Line("[Behaviour] Joining friend: Alice");
            Line("[Behaviour] Finished entering world.");
            Line("[Behaviour] OnPlayerJoined Alice (MJ) (" + alice + ")");
            Line("[Behaviour] OnPlayerJoined: ignored");
            Line("[Behaviour] OnPlayerJoinComplete Alice");
            Line("[Behaviour] OnPlayerLeft Bob (guest)");
            Line("[Behaviour] OnPlayerLeft Charlie (usr_unclosed");
            Line("[Behaviour] OnPlayerLeftRoom Bob");
            Line("[Behaviour] OnPlayerLeft: ignored");
            Line("[Behaviour] Switching Alice to avatar A to avatar Green");
            Line("[Network Processing] RPC invoked SwitchAvatar on AvatarPedestal for Bob");
            Line("[Video Playback] Attempting to resolve URL '" + url + "'");
            Line("[Video Playback] Resolving URL '" + url + "'");
            Line("[USharpVideo] Started video load for URL: " + url + ", requested by Alice");
            Line("User Bob added URL " + url);
            Line("[Video Playback] ERROR: offline", "Error");
            Line("[Video Playback] ERROR: offline", "Error");
            Line("[AVProVideo] Error: no stream", "Error");
            Line("Player: Attempted to play an untrusted URL", "Warning");
            Line(@"[VRC Camera] Took screenshot to: C:\Shots\meadow.png");
            Line($"[StickersManager] User {alice} (Alice (MJ)) spawned sticker {inventory}");
            Line("[Behaviour] Instantiated a (Clone [12] Portals/PortalInternalDynamic)");
            var notificationLine = lines.Count + 1;
            Line("Received Notification: " + notification);
            lines.AddRange(["", "春天", "", "last \"quoted\" line\">"]);
            Line("[API] AcceptNotification for notification:" + notification + "\">");
            Line("AnswerNotification for notification:" + notification.Replace("username:Alice", "username:")
                .Replace("id:" + alice, "id:") + "\">");
            Line("Remove notification from AllTime notifications:" + notification + "\">");
            Line("[ModerationManager] A vote kick has been initiated against Alice");
            Line("[ModerationManager] Vote to kick Bob");
            Line("[ModerationManager] This instance will be reset in 10 minutes");
            Line("[Behaviour] Received executive message: sample");
            Line("[Behaviour] OnLeftRoom");
            Line("[Behaviour] OnPlayerLeft Alice (MJ) (" + alice + ")");
            Line("Received Notification: <Notification from username:, sender user id:8JoV9XEdpo to  of type: localNotifs, id: not_2, created at: 12/10/2026 04:58:49 UTC, details: {{}}, type:localNotifs, m seen:False, message: \"Hi\">");
            Line("[Behaviour] Failed to join instance " + room);
            Line("[Behaviour] Master is not sending any events! Moving to a new instance.");
            Line("[Behaviour] OnPlayerJoined Guest");
            Line("VRCApplication: OnApplicationQuit at 1603.499");
            lines.Add("2026.12.10 18:40:23 Debug      -  VRCApplication: HandleApplicationQuit at 1604.287");
            var log = string.Join("\r\n", lines) + "\r\n";

            string[] ReadFixture(bool chunked)
            {
                var directory = Directory.CreateDirectory(Path.Combine(root.FullName, chunked ? "chunks" : "whole")).FullName;
                var store = Path.Combine(directory, "store");
                var path = Path.Combine(directory, first + ".txt");
                using var writer = new SegmentStreamWriter(store, VRChatSchema.Schema, "test");
                void Capture() => VRChatCollector.Capture(writer, directory, zone);
                if (chunked)
                {
                    var data = Encoding.UTF8.GetBytes(log);
                    var ends = new SortedSet<int> { data.Length };
                    foreach (var text in new[] { "    OSC enabled: True\r\n", "world: Meadow", "春", "last \"quoted\" line\">\r" })
                        ends.Add(Encoding.UTF8.GetByteCount(log.AsSpan(0, log.IndexOf(text, StringComparison.Ordinal))) +
                            (text == "春" ? 1 : Encoding.UTF8.GetByteCount(text)));
                    var random = new Random(17);
                    for (var end = 1; end < data.Length; end += random.Next(40, 350)) ends.Add(end);
                    using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    var start = 0;
                    foreach (var end in ends)
                    {
                        output.Write(data.AsSpan(start, end - start));
                        output.Flush();
                        Capture();
                        start = end;
                    }
                }
                else
                {
                    File.WriteAllText(path, log);
                    Capture();
                }

                using var db = DatabaseSnapshot.Open(writer.CurrentPath, SqliteOpenMode.ReadOnly);
                using var cmd = db.CreateCommand();
                void Equal(string sql, object value) => Expect(cmd.Scalar(sql), value, sql);
                Equal("SELECT count(*) FROM _coverage", 1L);
                Equal("SELECT json_extract(detail,'$.path') FROM _coverage WHERE evidence='schema_broken'", "player.id");
                Equal("SELECT count(*) FROM launch", 9L);
                Equal("SELECT count(*) FROM event WHERE kind='notification' AND content LIKE '%春天%'", 1L);
                Equal($"SELECT started_at FROM launch WHERE key='{first}' AND utc_offset_min=480", loggedAt - 4000);
                Equal("SELECT json_extract(environment_json,'$.Extra') FROM launch WHERE environment_json IS NOT NULL", "A: B  ");
                Equal("""SELECT json_extract(environment_json,'$."XR Device"') FROM launch WHERE environment_json IS NOT NULL""", "None");
                Equal("""SELECT json_extract(settings_json,'$."General Settings"."OSC enabled"') FROM launch WHERE settings_json IS NOT NULL""", "True");
                Equal("""SELECT json_extract(settings_json,'$."Audio Settings".Input') FROM launch WHERE settings_json IS NOT NULL""", "Mic A");
                Equal("SELECT group_concat(mode,',' ORDER BY seq) FROM launch", "desktop,vr,desktop");
                Equal("SELECT hmd_model FROM launch WHERE hmd_model IS NOT NULL AND mode IS NULL", "Headset A");
                Equal("SELECT json_extract(content,'$.device') FROM event WHERE kind='microphone'", "Mic A");
                Equal($"SELECT user_name FROM launch WHERE user_id='{self}'", "Me (x)");
                Equal($"SELECT location FROM event WHERE kind='player_left' AND player_id='{alice}'", room);
                Equal("SELECT json_extract(content,'$.sender_id') FROM event WHERE kind='notification' AND player_id IS NULL AND player_name IS NULL AND json_extract(content,'$.type')='localNotifs'", "8JoV9XEdpo");
                Equal("SELECT quit_at FROM launch WHERE quit_at IS NOT NULL", loggedAt);
                Equal($"SELECT count(*) FROM event WHERE logged_at!={loggedAt} OR launch!='{first}'", 0L);

                var kinds = Rows(db, "SELECT kind || '=' || count(*) FROM event GROUP BY kind ORDER BY kind");
                Expect(string.Join(" ", kinds),
                    "avatar_changed=1 avatar_pedestal=1 destination=2 entered=1 join_failed=2 joining=1 left_room=1 microphone=1 moderation=4 " +
                    "notification=4 player_joined=2 player_left=3 portal_spawned=1 screenshot=1 sticker=1 video=4 video_error=4", "events");
                Equal($"SELECT count(*) FROM event WHERE kind NOT IN ('join_failed','player_joined','microphone','notification') AND location IS NOT '{room}'", 0L);
                Equal("SELECT count(*) FROM event WHERE kind='join_failed' AND location IS NULL", 2L);
                Equal("SELECT count(*) FROM event WHERE kind='player_joined' AND player_name='Guest' AND location IS NULL", 1L);
                Equal("SELECT group_concat(json_extract(content,'$.stage'),',' ORDER BY line) FROM event WHERE kind='destination'", "requested,set");
                Equal("SELECT json_extract(content,'$.world_name') FROM event WHERE kind='joining'", "Meadow");
                Equal($"SELECT player_id FROM event WHERE player_name='Alice (MJ)' AND kind='player_joined' AND location='{room}'", alice);
                Equal("SELECT count(*) FROM event WHERE kind='player_left' AND player_id IS NULL AND player_name IN ('Bob (guest)','Charlie (usr_unclosed')", 2L);
                Equal("SELECT player_name FROM event WHERE json_extract(content,'$.avatar')='Green'", "Alice to avatar A");
                Equal("SELECT player_name FROM event WHERE kind='avatar_pedestal'", "Bob");
                Equal($"SELECT count(*) FROM event WHERE kind='video' AND json_extract(content,'$.url')='{url}'", 4L);
                Equal("SELECT group_concat(player_name,',' ORDER BY line) FROM event WHERE kind='video'", "Alice,Bob");
                Equal("SELECT count(*) FROM event WHERE kind='video_error' AND json_extract(content,'$.message')='[Video Playback] ERROR: offline'", 2L);
                Equal("SELECT json_extract(content,'$.path') FROM event WHERE kind='screenshot'", @"C:\Shots\meadow.png");
                Equal($"SELECT json_extract(content,'$.inventory_id') FROM event WHERE kind='sticker' AND player_name='Alice (MJ)' AND player_id='{alice}'", inventory);
                Equal($"SELECT json_extract(content,'$.message') FROM event WHERE line={notificationLine} AND player_id='{alice}' AND player_name='Alice'", "Hello\n\n春天\n\nlast \"quoted\" line");
                Equal("SELECT group_concat(json_extract(content,'$.action'),',' ORDER BY line) FROM event WHERE kind='notification' AND json_extract(content,'$.id')='not_1'", "received,accepted,answered");
                Equal("SELECT count(*) FROM event WHERE player_name IS NULL AND player_id IS NULL AND json_extract(content,'$.action')='answered'", 1L);
                var created = new DateTimeOffset(2026, 12, 10, 4, 58, 49, TimeSpan.Zero).ToUnixTimeMilliseconds();
                Equal($"""
                    SELECT count(*) FROM event WHERE json_extract(content,'$.id')='not_1' AND json_extract(content,'$.type')='invite'
                    AND json_extract(content,'$.created_at')={created} AND json_extract(content,'$.details')='world: Meadow, note: a:b'
                    """, 3L);
                Equal("SELECT count(*) FROM event WHERE kind IN ('moderation','join_failed') AND json_extract(content,'$.message') IS NOT NULL", 6L);
                Equal("SELECT count(*) FROM event WHERE kind IN ('entered','left_room','portal_spawned') AND content IS NULL", 3L);

                string[] Facts() => Rows(db, """
                    SELECT json_array(seq,key,started_at,utc_offset_min,environment_json,settings_json,mode,hmd_model,user_id,user_name,quit_at) AS fact, seq FROM launch
                    UNION ALL SELECT json_array(seq,launch,line,kind,logged_at,player_id,player_name,location,content), seq FROM event ORDER BY seq
                    """);
                var facts = Facts();
                Capture();
                Expect(Facts().SequenceEqual(facts), true, "idle poll");
                var check = SegmentChecker.Check(writer.CurrentPath);
                Expect(check.Valid, true, string.Join(", ", check.Errors));
                return facts;
            }

            var whole = ReadFixture(false);
            Expect(ReadFixture(true).SequenceEqual(whole), true, "facts in sequence across byte splits");
            Console.WriteLine("PASS: launch patches, all event kinds, UTC+8, identical whole and chunked replay, idle poll");

            void DriftChecks()
            {
                var directory = Directory.CreateDirectory(Path.Combine(root.FullName, "drift")).FullName;
                using var writer = new SegmentStreamWriter(Path.Combine(directory, "store"), VRChatSchema.Schema, "test");
                using var db = DatabaseSnapshot.Open(writer.CurrentPath, SqliteOpenMode.ReadOnly);
                using var cmd = db.CreateCommand();
                void Append(string name, params string[] lines)
                {
                    File.AppendAllLines(Path.Combine(directory, name + ".txt"), lines);
                    VRChatCollector.Capture(writer, directory, zone);
                }
                void Equal(string sql, object expected) => Expect(cmd.Scalar(sql), expected, sql);
                var entered = Header("[Behaviour] Finished entering world.");
                Append(first, Header("VR Disabled"), Header($"[Authentication] Preforming post login checks for Alice ({alice})"),
                    Header("[Behaviour] Joining " + room), Header("Received Notification: " + notification));
                Append(first, [.. Enumerable.Repeat("Hello", 200)]);
                Append(first, "end\">", entered, Header($"[Video Playback] Resolving URL '{url}'"));
                Equal("SELECT count(*) FROM _coverage", 0L);
                Equal("SELECT group_concat(kind,',' ORDER BY seq) FROM event", "joining,notification,entered,video");
                Append(first, [.. Enumerable.Repeat("Alice", 200), Header("ignored")]);
                Equal("SELECT count(*) FROM _coverage", 0L);

                Append(second, [.. Enumerable.Repeat("Alice", 199).Append("   ")]);
                Equal("SELECT count(*) FROM _coverage", 0L);
                Append(second, [.. Enumerable.Repeat("Alice", 200)]);
                Append(second, Header("VR Disabled").Replace("2026.12", "2026.13"),
                    Header("Received Notification: " + notification.Replace("12/10/2026", "bad") + "\">"),
                    Header("[StickersManager] User Alice spawned sticker unknown"),
                    Header("[Authentication] Preforming post login checks for Alice"),
                    Header("[Behaviour] OnPlayerJoined Alice"), Header($"[Video Playback] Resolving URL '{url}"),
                    Header("[UserInfoLogger] Environment Info:"), "Alice",
                    Header("[UserInfoLogger] User Settings Info:"), "General Settings:", "Alice",
                    entered);
                string[] paths = ["log.header", "log.timestamp", "notification", "sticker", "login", "player.id",
                    "video.url", "environment_json", "settings_json", "launch.user_id", "launch.mode", "event.joining"];
                Equal("SELECT count(*) FROM _coverage", (long)paths.Length);
                Equal($"SELECT json_extract(detail,'$.at') FROM _coverage WHERE json_extract(detail,'$.path')='launch.user_id'", $"{second}:412");
                Equal($"""
                    SELECT group_concat(json_extract(detail,'$.path'),',' ORDER BY seq) FROM _coverage
                    WHERE mode='drift' AND evidence='schema_broken' AND json_extract(detail,'$.at') GLOB '{second}:[0-9]*'
                    AND detail NOT LIKE '%Alice%' AND detail NOT LIKE '%Hello%' AND detail NOT LIKE '%example.test%'
                    """, string.Join(",", paths));
                Equal($"SELECT count(*) FROM event WHERE launch='{second}'", 2L);
                Equal($"SELECT player_name FROM event WHERE launch='{second}' AND kind='player_joined' AND player_id IS NULL", "Alice");
                Equal($"SELECT line FROM event WHERE launch='{second}' AND kind='entered' AND location IS NULL", 412L);
                Equal($"SELECT environment_json FROM launch WHERE key='{second}' AND environment_json IS NOT NULL", "{}");
                Equal($"SELECT settings_json FROM launch WHERE key='{second}' AND settings_json IS NOT NULL", """{"General Settings":{}}""");
            }
            DriftChecks();
            Console.WriteLine("PASS: broken log formats, private details, continued notification and launch across polls");

            var logs = Directory.CreateDirectory(Path.Combine(root.FullName, "lifecycle")).FullName;
            using var writer = new SegmentStreamWriter(Path.Combine(root.FullName, "lifecycle-store"), VRChatSchema.Schema, "test");
            using var database = DatabaseSnapshot.Open(writer.CurrentPath, SqliteOpenMode.ReadOnly);
            using var query = database.CreateCommand();
            void Poll() => VRChatCollector.Capture(writer, logs, zone);
            void Check(string sql, object expected) => Expect(query.Scalar(sql), expected, sql);
            var file = Path.Combine(logs, first + ".txt");
            var next = Path.Combine(logs, second + ".txt");
            var join = Header("[Behaviour] Joining " + room) + "\n";
            var repeated = Header("[AVProVideo] Error: unavailable") + "\n";
            File.WriteAllText(file, join + repeated + repeated);
            Poll();
            File.WriteAllText(next, Header("[Behaviour] OnPlayerJoined Alice") + "\n");
            Poll();
            Check("SELECT count(started_at) FROM launch", 2L);
            Check("SELECT count(quit_at) FROM launch", 0L);
            Check($"SELECT count(*) FROM event WHERE launch='{second}' AND location IS NULL", 1L);

            File.Move(file, file + ".old");
            File.WriteAllText(file, join + repeated + repeated);
            Poll();
            File.WriteAllText(file, join);
            Poll();
            File.AppendAllText(file, repeated + repeated + repeated);
            Poll();
            Check($"SELECT count(*) FROM event WHERE kind='video_error' AND location='{room}'", 3L);
            File.WriteAllText(file, (join + repeated + repeated + repeated).Replace("unavailable", "unsupported"));
            Poll();
            Check("SELECT count(*) FROM event WHERE kind='video_error'", 6L);
            Check("SELECT count(*) FROM event WHERE kind='joining'", 1L);
            File.Delete(file);
            Poll();
            Poll();
            Check($"SELECT group_concat(kind,',' ORDER BY seq) FROM source_file WHERE key='{first}'", "initial,replaced,truncated,rewritten,missing");

            // Invalid UTF-8 after a complete event must roll back both the event and cursor of only that file.
            var cursorSql = $"SELECT value_json FROM _progress WHERE scope='cursor:{second}'";
            var cursor = query.Scalar(cursorSql)!;
            var validLength = new FileInfo(next).Length;
            using (var output = File.Open(next, FileMode.Append))
            {
                output.Write(Encoding.UTF8.GetBytes(repeated + Header("[Video Playback] Resolving URL 'broken") + "\n"));
                output.Write([0xff, 0x0a]);
            }
            var later = Path.Combine(logs, "output_log_2026-12-12_09-12-13.txt");
            File.WriteAllText(later, Header("[Behaviour] OnPlayerJoined Bob") + "\n");
            Poll();
            Check("SELECT count(*) FROM event WHERE launch='output_log_2026-12-12_09-12-13' AND player_name='Bob'", 1L);
            Check(cursorSql, cursor);
            Check($"SELECT count(*) FROM event WHERE launch='{second}' AND kind='video_error'", 0L);
            Check($"SELECT count(*) FROM _coverage WHERE scope='{second}' AND evidence='read_failed'", 1L);
            Check("SELECT count(*) FROM _coverage WHERE evidence='schema_broken' AND json_extract(detail,'$.path')='video.url'", 0L);
            using (var output = File.OpenWrite(next)) output.SetLength(validLength);
            File.AppendAllText(next, repeated);
            Poll();
            Check($"SELECT count(*) FROM event WHERE launch='{second}' AND kind='video_error'", 1L);
            Console.WriteLine("PASS: separate launches, missing/replaced/truncated/rewritten files, occurrence counts, per-file rollback");
        }
        finally { root.Delete(true); }

        static string Header(string message, string level = "Debug") => $"2026.12.10 18:40:22 {level,-10} -  {message}";
        static void Expect(object? actual, object expected, string label)
        {
            if (!Equals(actual, expected)) throw new Exception($"{label}: expected {expected}, got {actual}");
        }
        static string[] Rows(SqliteConnection db, string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            using var rows = cmd.ExecuteReader();
            var result = new List<string>();
            while (rows.Read()) result.Add(rows.GetString(0));
            return result.ToArray();
        }
    }
}
