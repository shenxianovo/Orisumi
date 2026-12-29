using System.Text;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Collectors.Valorant;
using Orisumi.Core;
using Orisumi.Query;
using Orisumi.Cli;

internal static class ValorantChecks
{
    internal static void Run()
    {
        const string match = "00000000-0000-0000-0000-000000000001";
        const string party = "00000000-0000-0000-0000-000000000002";
        const string agent = "00000000-0000-0000-0000-000000000003";
        const string other = "00000000-0000-0000-0000-000000000004";
        const string header = "Log file open, 12/21/26 15:37:39\r\nTime Zone UTC/GMT 8:00\r\n";
        const string partyPath = "/parties/v1/parties/" + party;
        const string pregame = "/pregame/v1/matches/" + match;
        const string core = "/core-game/v1/matches/";
        const string map = "LogMapLoadModel: Update: [Map Name: Port | Changed: FALSE] [Local World: TRUE] [URL: private?game=/Game/GameModes/Bomb/BombGameMode.BombGameMode_C#123]";
        const string win = "LogShooterGameState: Match Ended: Completion State: 'Completed'. Winning Team: 'Red' (Defender)";
        const string draw = "LogShooterGameState: Match Ended: Completion State: 'VoteDraw'. Winning Team: 'null' (no role)";
        const string vote = "LogVoteControllerComponent: Making vote request for option 否";
        string Query(string action, string path, int code = 200) =>
            $"LogPlatformCommon: Platform HTTP Query End. QueryName: [{action}], URL [POST https://example.test{path}?key=private], TraceID: [private] Response Code: [{code}], Seconds Since Query [0.100]";
        string Flow(string from, string to) => $"LogGameFlowStateManager: [PlatformTime: 123] Transitioning from {from} to {to}";
        string Line(string body, string time = "07.40.44:957") => $"[2026.12.21-{time}][  1]{body}\r\n";
        string Lines(params string[] items) => string.Concat(items.Select(item => Line(item)));

        var temp = Directory.CreateTempSubdirectory("orisumi-valorant-");
        try
        {
            var store = new Store(Path.Combine(temp.FullName, "store"));
            var cn = temp.CreateSubdirectory("无畏契约").FullName;
            var global = temp.CreateSubdirectory("VALORANT").FullName;
            var current = Path.Combine(cn, "ShooterGame.log");
            var backup = Path.Combine(cn, "ShooterGame-backup-2026.12.21-08.19.14.log");
            SegmentStreamWriter Open() => new(store.Root, ValorantSchema.Schema, "test");
            void Capture(SegmentStreamWriter writer)
            {
                ValorantCollector.Capture(writer, "cn", cn);
                ValorantCollector.Capture(writer, "global", global);
            }
            var time = DateTimeOffset.Parse("2026-12-21T07:40:44.957Z").ToUnixTimeMilliseconds();
            var range = new QueryRange(TimeZoneInfo.Utc, time - 3600000, time + 86400000);
            EventEntry[] Events(params string[] kinds) => EventQuery.Read(store, range, ["valorant"], kinds, null).ToArray();
            string segment;
            object? Scalar(string sql)
            {
                using var db = DatabaseSnapshot.Open(segment, SqliteOpenMode.ReadOnly);
                using var cmd = db.CreateCommand();
                return cmd.Scalar(sql);
            }

            var first = header + Lines(
                Query("Party_EnterMatchmakingQueue", partyPath + "/matchmaking/join", 404),
                Query("Party_EnterMatchmakingQueue", partyPath + "/matchmaking/join"),
                Query("Pregame_GetMatch", pregame), Query("Pregame_GetMatch", pregame),
                Flow("TransitionToPregame", "Pregame"),
                Query("Pregame_SelectCharacter", pregame + "/select/" + agent),
                Query("Pregame_LockCharacter", pregame + "/lock/" + agent),
                Query("CoreGame_FetchMatch", core + match),
                $"LogRiotGamesApiClient: Warning: [RiotGamesApi LogMessage] chat: chat: presence logging, muc {match}-red@ares-coregame.vp1.pvp.net removed from join queue",
                $"LogRNetVoiceManager: Joining Team Voice Room {match}-tm2 after retrieving match token",
                "LogRNetVoiceManager: HandleConnectionSuccess (Team) (gen = 0)",
                map, map, "LogShooterPlayerController: Warning: Shooter Player Controller received PlayerState. Current character: Default__Sprinter_PC_C",
                Flow("TransitionToInGame", "InGame"), "LogShooterGameState: Warning: Gameplay started at local time 44.945312 (server time 45.292187)",
                "LogShooterGameState: Warning: AShooterGameState::OnRoundEnded for round '0'");
            var tail = Lines(vote, vote, win, Flow("TransitionToMainMenu", "MainMenu"), Query("CoreGame_FetchMatch", core + match),
                "LogUINavigationModel: Warning: Current Url: main/hub/lobby/matchdetails/eogmatchsummary/eogmatchscoreboard");
            var bytes = Encoding.UTF8.GetBytes(first + tail);
            var cut = Encoding.UTF8.GetByteCount(first + Line(vote).Split('否')[0]) + 1;
            using (var writer = Open())
            {
                segment = writer.CurrentPath;
                Capture(writer);
                File.WriteAllText(current, header[..35]);
                Capture(writer);
                Check(Events().Length == 0, "wait for the time zone");
                File.WriteAllBytes(current, bytes[..cut]);
                File.WriteAllText(Path.Combine(cn, "cef3.log"), header + Line(win));
                Capture(writer);
                Check(Events("vote", "match_ended").Length == 0, "incomplete UTF-8 and unrelated logs");
                Check(Events("log_opened").Single().At == time - 185957, "local opening time uses the explicit UTC offset");
                var queued = Events("queue_entered").Single();
                Check(queued.At == time && queued.Data["party_id"]!.ToString() == party && queued.Data["line"]!.GetValue<long>() == 4,
                    "only successful requests, UTC milliseconds and source line");
                Check(Events("match_found", "map_loaded").Length == 2 && Events("team_voice_joined").Single().Data["match_id"]!.ToString() == match,
                    "coalesce model refreshes, associate the actual voice connection");
            }

            using (var writer = Open())
            {
                using (var append = File.Open(current, FileMode.Append)) append.Write(bytes.AsSpan(cut));
                Capture(writer);
                Capture(writer);
                Check(Events("vote").Length == 2 && Events("match_found").Length == 1, "restart, duplicate occurrences and postgame refresh");
                var result = Events("match_ended").Single();
                Check(result.Data["result"]!.ToString() == "win" && result.Data["agent"]!.ToString() == "Sprinter" &&
                    result.Data["mode"]!.ToString() == "BombGameMode" && result.Data["map"]!.ToString() == "Port" &&
                    result.Data["match_id"]!.ToString() == match && result.Ref!.StartsWith("valorant/"), "match context survives restart");
                Check(Events("round_ended").Single().Data["round"]!.GetValue<int>() == 0 &&
                    Events("agent_locked").Single().Data["agent_id"]!.ToString() == agent, "round and lock-in");
                Check(Scalar("SELECT count(*) FROM _coverage") is 0L, "clean replay");

                File.AppendAllText(current, Line("Log file closed, 12/21/26 15:41:00"));
                File.Copy(current, backup);
                File.WriteAllText(current, header.Replace("15:37:39", "15:41:05") + Lines(
                    Query("Pregame_GetMatch", pregame), Flow("TransitionToPregame", "Pregame"), Flow("Pregame", "TransitionToMainMenu"),
                    Flow("TransitionToMainMenu", "MainMenu"), Query("CoreGame_FetchMatch", core + other), Flow("TransitionToInGame", "InGame"), win));
                File.WriteAllText(Path.Combine(global, "ShooterGame.log"), header + Lines(
                    Query("Party_PlayerJoin", $"/parties/v1/players/{agent}/joinparty/{party}"),
                    Query("Party_LeaveMatchmakingQueue", partyPath + "/matchmaking/leave"),
                    Query("CoreGame_FetchMatch", core + match), Flow("TransitionToInGame", "InGame"),
                    "LogShooterGameState: Warning: AShooterGameState::OnRoundEnded for round '18'", draw));
                Capture(writer);
                Check(Events("log_opened").Length == 3 && Events("vote").Length == 2 && Events("log_closed").Length == 1,
                    "copy rotation catches the unread suffix, reused active path and separate edition");
                Check(Events("pregame_aborted").Any(e => e.Data["match_id"]!.ToString() == match), "return to the menu from pregame");
                Check(Events("party_joined", "queue_left").All(e => e.Data["party_id"]!.ToString() == party) &&
                    Events("party_joined", "queue_left").Length == 2, "global party paths");
                var ends = Events("match_ended");
                Check(ends.Length == 3 && ends.Single(e => e.Data["edition"]!.ToString() == "global").Data["result"]!.ToString() == "draw" &&
                    ends.Single(e => e.Data["match_id"]!.ToString() == other).Data["result"] == null, "draw, aborted pregame, no guessed team");
                Check(Scalar("SELECT count(*) FROM event WHERE content LIKE '%private%'") is 0L &&
                    Scalar("SELECT count(*) FROM _progress WHERE value_json LIKE '%private%'") is 0L, "no request or map URL retained");

                File.WriteAllText(backup, first);
                Capture(writer);
                File.WriteAllText(backup, first + tail + Line(vote));
                Capture(writer);
                Check(Events("vote").Length == 3 && Events("match_ended").Length == 3, "truncate and re-append with occurrence counts");
                File.AppendAllText(current, Line(vote));
                using (var append = File.Open(current, FileMode.Append)) append.Write([0xff, 10]);
                Capture(writer);
                Check(Events("vote").Length == 3 && Scalar("SELECT count(*) FROM _coverage WHERE evidence='read_failed'") is 1L,
                    "failed batch rolls back facts");
                using (var fix = File.OpenWrite(current)) fix.SetLength(fix.Length - 2);
                File.AppendAllText(current, Line("LogShooterGameState: Match Ended: private"));
                Capture(writer);
                Check(Events("vote").Length == 4 && Scalar("SELECT count(*) FROM _coverage WHERE evidence='schema_broken' AND detail NOT LIKE '%private%'") is 1L,
                    "cursor rolls back too, format drift omits values");
                File.AppendAllText(current, Lines(Flow("InGame", "TransitionToMainMenu"), Flow("TransitionToMainMenu", "MainMenu"),
                    Query("CoreGame_FetchMatch", core + agent),
                    $"LogRiotGamesApiClient: Warning: chat: presence logging, muc {agent}-2@ares-coregame.vp1.pvp.net removed from join queue",
                    Flow("TransitionToInGame", "InGame"), Flow("InGame", "TransitionToMainMenu"), Flow("TransitionToMainMenu", "MainMenu")));
                ValorantCollector.Capture(writer, "cn", cn, reconcile: false);
                Check(Events("game_left").Length == 2 && Events("match_ended").Length == 3 &&
                    Events("team_channel").Any(e => e.Data["team"]!.ToString() == "2"), "numeric team and game exit without a result");
                File.AppendAllText(current, Lines(
                    Query("CoreGame_FetchMatch", core + agent),
                    $"LogRiotGamesApiClient: Warning: chat: presence logging, muc {agent}-blue@ares-coregame.jp1.pvp.net removed from join queue",
                    Flow("TransitionToInGame", "InGame"), win, Flow("TransitionToMainMenu", "MainMenu"),
                    Query("Pregame_GetMatch", "/pregame/v1/matches/" + party),
                    Flow("Pregame", "TransitionToMainMenu"), Flow("TransitionToMainMenu", "MainMenu"),
                    Query("CoreGame_FetchMatch", core + agent),
                    "LogUINavigationModel: Warning: Current Url: main/hub/lobby/matchdetails/eogmatchsummary/eogmatchscoreboard"));
                Capture(writer);
                Check(Events("match_ended").Any(e => e.Data["match_id"]?.ToString() == agent && e.Data["result"]?.ToString() == "loss")
                    && Events("match_found").Count(e => e.Data["match_id"]?.ToString() == agent) == 1, "same-launch reconnect vs postgame refresh");
                Check(Events("scoreboard_opened").Any(e => e.Data["match_id"]?.ToString() == agent), "aborted pregame has no scoreboard");
                File.WriteAllText(Path.Combine(cn, "ShooterGame-backup-empty.log"), "");
                File.Delete(current);
                Capture(writer);
                Capture(writer);
                Check(Scalar("SELECT count(*) FROM _coverage WHERE evidence='source_missing'") is 1L, "lost active log recorded once");
            }
            Check(SegmentChecker.Check(segment).Valid, "valid segment");
            var original = Events("match_ended").Single(e => e.Data["result"]?.ToString() == "win");
            File.Delete(store.SegmentPointerFile("facts", "valorant"));
            using (var rebuilt = Open()) Capture(rebuilt);
            var results = Events("match_ended");
            Check(results.Length == 4 && results.Single(e => e.Data["result"]?.ToString() == "win").Ref == original.Ref,
                "a new stream replaying surviving files preserves the earliest ref");
            var day = DayQuery.Read(store, DayRange.Create("2026-12-21", "Asia/Shanghai")).Devices.Single();
            Check(day.Activities["valorant"]["match_ended"] == 4, "day counts the two editions by log time, once across streams");
            Console.WriteLine("PASS: VALORANT editions, actions, match context, rollover, recovery and queries");
        }
        finally { temp.Delete(true); }
    }
}
