using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orisumi.Capture.Segments;

namespace Orisumi.Collectors.Valorant;

internal sealed class ParserState
{
    public bool Closed { get; set; }
    public string? Player { get; set; }
    public string? Match { get; set; }
    public string? LastGame { get; set; }
    public HashSet<string> Finished { get; set; } = [];
    public string? Map { get; set; }
    public string? Mode { get; set; }
    public string? Agent { get; set; }
    public string? Team { get; set; }
    public string? VoiceMatch { get; set; }
    public string? VoiceParty { get; set; }

    public void Leave()
    {
        Match = Map = Mode = Agent = Team = VoiceMatch = null;
    }
}

internal sealed partial class LogParser(SegmentRound round, string edition, string launch, DateTimeOffset opened,
    ParserState state, FileDeduplication seen)
{
    private readonly long observed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private const string Id = @"[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}";

    [GeneratedRegex(@"Transitioning from (\w+) to (\w+)$")]
    private static partial Regex Transition();
    [GeneratedRegex(@"\[Map Name: (\w+) \|.*?/Game/GameModes/[\w/]+/(\w+)\.")]
    private static partial Regex Map();
    [GeneratedRegex(@"Current character: Default__(\w+)_PC_C$")]
    private static partial Regex Character();
    [GeneratedRegex(@"muc (" + Id + @")-(red|blue|\d+)@ares-coregame\.\S+ removed from join queue$")]
    private static partial Regex Channel();
    [GeneratedRegex(@"Joining (Team|Party) Voice Room (" + Id + @")-(tm\d+|pty)\b")]
    private static partial Regex VoiceRoom();
    [GeneratedRegex(@"OnRoundEnded for round '(\d+)'")]
    private static partial Regex RoundEnd();
    [GeneratedRegex(@"Gameplay started at local time [\d.]+ \(server time ([\d.]+)\)")]
    private static partial Regex Gameplay();
    [GeneratedRegex(@"Match Ended: Completion State: '(\w+)'\. Winning Team: '([^']*)' \(([\w ]+)\)")]
    private static partial Regex Result();
    [GeneratedRegex(@"Making vote request for option ([\w ]{1,40})$")]
    private static partial Regex Vote();

    internal void Line(int line, string raw)
    {
        if (line == 1)
        {
            Write(line, raw, opened.ToUnixTimeMilliseconds(), "log_opened",
                new() { ["utc_offset_min"] = (int)opened.Offset.TotalMinutes });
            return;
        }
        if (raw.Length < 27 || raw[0] != '[' || raw[24] != ']' || raw[25] != '[') return;
        var end = raw.IndexOf(']', 26);
        if (end < 0 || !raw.AsSpan(end + 1).StartsWith("Log")) return;
        var message = raw[(end + 1)..].TrimEnd();
        if (!DateTimeOffset.TryParseExact(raw.AsSpan(1, 23), "yyyy.MM.dd-HH.mm.ss:fff", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var time))
        {
            Broken(line, "log.timestamp");
            return;
        }
        var at = time.ToUnixTimeMilliseconds();
        void Emit(string kind, JsonObject? content = null) => Write(line, raw, at, kind, content, state.Match);
        switch (message)
        {
            case var s when s.StartsWith("LogPlatformCommon: Platform HTTP Query End.", StringComparison.Ordinal):
                Action(line, raw, at, s);
                break;
            case var s when s.StartsWith("LogGameFlowStateManager:") && s.Contains("Transitioning from "):
                var flow = Transition().Match(s);
                if (!flow.Success) { Broken(line, "flow"); break; }
                switch (flow.Groups[1].Value, flow.Groups[2].Value)
                {
                    case ("Pregame", "TransitionToMainMenu"):
                        Emit("pregame_aborted");
                        if (state.Match != null) state.Finished.Add(state.Match);
                        break;
                    case ("InGame", "TransitionToMainMenu"):
                        Emit("game_left");
                        break;
                    case (_, "MainMenu"):
                        Emit("menu");
                        state.Leave();
                        break;
                    case (_, "Pregame"):
                        if (state.Match == null) Broken(line, "pregame.match_id");
                        Emit("pregame");
                        break;
                    case (_, "InGame"):
                        if (state.Match == null) Broken(line, "game.match_id");
                        state.LastGame = state.Match;
                        Emit("game_entered");
                        break;
                }
                break;
            case var s when s.StartsWith("LogMapLoadModel: Update:") && s.Contains("/Game/GameModes/"):
                var map = Map().Match(s);
                if (!map.Success) { Broken(line, "map"); break; }
                if (state.Map == map.Groups[1].Value && state.Mode == map.Groups[2].Value) break;
                state.Map = map.Groups[1].Value;
                state.Mode = map.Groups[2].Value;
                Emit("map_loaded", new() { ["map"] = state.Map, ["mode"] = state.Mode });
                break;
            case var s when s.StartsWith("LogShooterPlayerController:") && s.Contains("received PlayerState"):
                var character = Character().Match(s);
                if (!character.Success) { Broken(line, "agent"); break; }
                state.Agent = character.Groups[1].Value;
                Emit("agent", new() { ["agent"] = state.Agent });
                break;
            case var s when s.StartsWith("LogRiotGamesApiClient:") && s.Contains("@ares-coregame.") && s.Contains("removed from join queue"):
                var channel = Channel().Match(s);
                if (!channel.Success)
                {
                    if (!s.Contains("-all@ares-coregame.")) Broken(line, "team.channel");
                    break;
                }
                var id = channel.Groups[1].Value.ToLowerInvariant();
                var team = channel.Groups[2].Value;
                if (id == state.Match) state.Team = team;
                Write(line, raw, at, "team_channel", new() { ["team"] = team }, id);
                break;
            case var s when s.StartsWith("LogRNetVoiceManager: Joining ") && s.Contains(" Voice Room "):
                var voice = VoiceRoom().Match(s);
                if (!voice.Success) { Broken(line, "voice.room"); break; }
                var room = voice.Groups[2].Value.ToLowerInvariant();
                if (voice.Groups[1].Value == "Team") state.VoiceMatch = room;
                else state.VoiceParty = room;
                break;
            case var s when s.StartsWith("LogRNetVoiceManager: HandleConnectionSuccess (Team)"):
                Write(line, raw, at, "team_voice_joined", match: state.VoiceMatch);
                break;
            case var s when s.StartsWith("LogRNetVoiceManager: HandleConnectionSuccess (Party)"):
                Write(line, raw, at, "party_voice_joined", party: state.VoiceParty);
                break;
            case var s when s.StartsWith("LogShooterGameState:") && s.Contains("Gameplay started at"):
                var gameplay = Gameplay().Match(s);
                if (double.TryParse(gameplay.Groups[1].Value, CultureInfo.InvariantCulture, out var seconds))
                    Emit("gameplay_started", new() { ["server_seconds"] = seconds });
                else Broken(line, "gameplay_started");
                break;
            case var s when s.StartsWith("LogShooterGameState:") && s.Contains("OnRoundEnded"):
                if (int.TryParse(RoundEnd().Match(s).Groups[1].Value, out var number))
                    Emit("round_ended", new() { ["round"] = number });
                else Broken(line, "round_ended");
                break;
            case var s when s.StartsWith("LogShooterGameState: Match Ended:"):
                var result = Result().Match(s);
                if (!result.Success) { Broken(line, "match_ended"); break; }
                if (state.Match == null) Broken(line, "result.match_id");
                else state.Finished.Add(state.Match);
                var winner = result.Groups[2].Value.ToLowerInvariant();
                Emit("match_ended", new()
                {
                    ["completion"] = result.Groups[1].Value,
                    ["winner"] = winner is "red" or "blue" ? winner : null,
                    ["role"] = result.Groups[3].Value is "no role" ? null : result.Groups[3].Value,
                    ["team"] = state.Team, ["map"] = state.Map, ["mode"] = state.Mode, ["agent"] = state.Agent
                });
                break;
            case var s when s.StartsWith("LogVoteControllerComponent: Making vote request"):
                var vote = Vote().Match(s);
                if (vote.Success) Emit("vote", new() { ["option"] = vote.Groups[1].Value });
                else Broken(line, "vote");
                break;
            case "LogUINavigationModel: Warning: Current Url: main/settingsingame":
                Emit("settings_opened");
                break;
            case "LogUINavigationModel: Warning: Current Url: main/hub/lobby/matchdetails/eogmatchsummary/eogmatchscoreboard":
                Write(line, raw, at, "scoreboard_opened", match: state.LastGame);
                break;
            case var s when s.StartsWith("Log file closed,"):
                state.Closed = true;
                Emit("log_closed");
                break;
        }
    }

    // Only the query name, success and whitelisted path IDs are facts. Never persist URLs or response text.
    private void Action(int line, string raw, long at, string message)
    {
        const string prefix = "QueryName: [";
        var start = message.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0) return;
        start += prefix.Length;
        var end = message.IndexOf(']', start);
        if (end < 0) { Broken(line, "query.name"); return; }
        var query = message[start..end];
        if (!query.StartsWith("Party_", StringComparison.Ordinal) && !query.StartsWith("Pregame_", StringComparison.Ordinal)
            && query != "CoreGame_FetchMatch") return;
        var urlEnd = message.IndexOf(']', end + 1);
        if (urlEnd < 0 || !message.AsSpan(urlEnd).Contains("Response Code: [2", StringComparison.Ordinal)) return;
        var path = message.AsSpan(end + 1, urlEnd - end - 1);
        var suffix = path.IndexOf('?');
        if (suffix >= 0) path = path[..suffix];
        switch (query)
        {
            case "Party_FetchPlayer":
                if (After(path, "/players/") is not { } player) { Broken(line, "player.id"); return; }
                if (state.Player == player) return;
                state.Player = player;
                Write(line, raw, at, "player", new() { ["player_id"] = player });
                return;
            case "Pregame_GetMatch":
            case "CoreGame_FetchMatch":
                if (After(path, "/matches/") is not { } id) { Broken(line, "match.id"); return; }
                // A finished game's GET can recur in the lobby. An unfinished game can be rejoined.
                if (state.Match == id || state.Finished.Contains(id)) return;
                if (state.LastGame == id)
                {
                    if (query == "CoreGame_FetchMatch") state.Match ??= id;
                    return;
                }
                state.Leave();
                state.Match = id;
                Write(line, raw, at, "match_found", new() { ["phase"] = query == "Pregame_GetMatch" ? "pregame" : "game" }, id);
                return;
            case "Pregame_SelectCharacter":
            case "Pregame_LockCharacter":
                var select = query == "Pregame_SelectCharacter";
                if (After(path, "/matches/") is not { } match || After(path, select ? "/select/" : "/lock/") is not { } agent)
                { Broken(line, "pregame.character"); return; }
                Write(line, raw, at, select ? "agent_selected" : "agent_locked", new() { ["agent_id"] = agent }, match);
                return;
        }
        var kind = query switch
        {
            "Party_EnterMatchmakingQueue" => "queue_entered",
            "Party_LeaveMatchmakingQueue" => "queue_left",
            "Party_ChangeQueue" => "queue_changed",
            "Party_RequestToJoinParty" => "party_requested",
            "Party_PlayerJoin" => "party_joined",
            "Party_PlayerLeave" => "party_left",
            _ => null
        };
        if (kind == null) return;
        var segment = query switch
        {
            "Party_PlayerJoin" => "/joinparty/",
            "Party_PlayerLeave" => "/leaveparty/",
            _ => "/parties/v1/parties/"
        };
        if (After(path, segment) is not { } party) { Broken(line, "party.id"); return; }
        Write(line, raw, at, kind, party: party);
    }

    private static string? After(ReadOnlySpan<char> path, string segment)
    {
        var start = path.IndexOf(segment, StringComparison.Ordinal);
        if (start < 0) return null;
        var value = path[(start + segment.Length)..];
        return value.Length >= 36 && (value.Length == 36 || value[36] == '/') &&
            Guid.TryParseExact(value[..36], "D", out var id) ? id.ToString("D") : null;
    }

    private void Broken(int line, string path) => new DriftProbe(round, $"{launch}:{line}", observedAt: observed).Broken(path);

    private void Write(int line, string raw, long at, string kind, JsonObject? content = null,
        string? match = null, string? party = null)
    {
        if (!seen.Observe(Encoding.UTF8.GetBytes(raw))) return;
        round.WriteEvent("event", observed, new Dictionary<string, object?>
        {
            ["edition"] = edition, ["launch"] = launch, ["line"] = line, ["kind"] = kind, ["logged_at"] = at,
            ["match_id"] = match, ["party_id"] = party, ["content"] = content?.ToJsonString()
        }, eventAtUtcMs: at);
    }
}
