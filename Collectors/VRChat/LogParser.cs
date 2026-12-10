using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orisumi.Capture.Segments;

namespace Orisumi.Collectors.VRChat;

internal sealed partial class LogParser(SegmentRound round, string launch, ParserState state, FileDeduplication seen, TimeZoneInfo zone)
{
    private readonly long observed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    // Keep world names, player names and messages readable and searchable in SQLite, as other transcripts do.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"^\d{4}\.\d{2}\.\d{2} \d{2}:\d{2}:\d{2} \w+ +-  ")]
    private static partial Regex Header();

    internal void Line(int number, string line)
    {
        var header = Header().Match(line);
        if (header.Success)
        {
            FinishPending();
            var message = line[header.Length..];
            var kind = message.TrimEnd() switch
            {
                "[UserInfoLogger] Environment Info:" => "environment_json",
                "[UserInfoLogger] User Settings Info:" => "settings_json",
                _ => LogEvents.NotificationAction(message),
            };
            if (kind != null)
            {
                state.Pending = new(number, line, kind, []);
                if (IsNotification(kind) && line.EndsWith("\">", StringComparison.Ordinal)) FinishPending();
            }
            else
                Process(number, line, message);
        }
        else if (state.Pending is { } pending)
        {
            if (!IsNotification(pending.Kind) && string.IsNullOrWhiteSpace(line))
                FinishPending();
            else
            {
                pending.Continuations.Add(line);
                if (IsNotification(pending.Kind) && line.EndsWith("\">", StringComparison.Ordinal)) FinishPending();
            }
        }
    }

    private static bool IsNotification(string kind) => kind is "received" or "accepted" or "answered";

    private void FinishPending()
    {
        if (state.Pending is not { } pending) return;
        state.Pending = null;
        var raw = string.Join('\n', pending.Continuations.Prepend(pending.Header));
        Process(pending.Line, raw, raw[Header().Match(pending.Header).Length..], pending);
    }

    private void Process(int number, string raw, string message, PendingEntry? pending = null)
    {
        if (!DateTime.TryParseExact(raw.AsSpan(0, 19), "yyyy.MM.dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var local)) return;
        var loggedAt = VRChatCollector.LocalTime(local, zone).ToUnixTimeMilliseconds();
        if (pending != null && !IsNotification(pending.Kind))
        {
            Patch(new() { [pending.Kind] = Info(pending).ToJsonString(Json) });
            return;
        }
        if (LaunchFields(message, loggedAt) is { } fields)
        {
            Patch(fields);
            return;
        }

        // Rebuild room context even for previously committed entries during a file replay.
        var item = pending == null ? LogEvents.Parse(message, state) : LogEvents.Notification(message, pending.Kind, state.Location);
        if (item == null || !seen.Observe(Encoding.UTF8.GetBytes(raw))) return;
        round.WriteEvent("event", observed, new Dictionary<string, object?>
        {
            ["launch"] = launch, ["line"] = number, ["kind"] = item.Kind, ["logged_at"] = loggedAt,
            ["player_id"] = item.PlayerId, ["player_name"] = item.PlayerName,
            ["location"] = item.Location, ["content"] = item.Content?.ToJsonString(Json),
        }, eventAtUtcMs: loggedAt);

        void Patch(Dictionary<string, object?> values)
        {
            if (!seen.Observe(Encoding.UTF8.GetBytes(raw))) return;
            var previous = round.GetState("launch", launch)!.Values;
            var changed = values.Where(p => !Equals(previous.GetValueOrDefault(p.Key), p.Value) &&
                (p.Key != "quit_at" || !previous.ContainsKey("quit_at"))).ToDictionary();
            if (changed.Count > 0)
                round.WriteState("launch", launch, "set", observed, "replay", changed, eventAtUtcMs: loggedAt);
        }
    }

    private static Dictionary<string, object?>? LaunchFields(string message, long loggedAt)
    {
        const string hmd = "STEAMVR HMD Model: ";
        const string login = "] Preforming post login checks for ";
        if (message == "VR Disabled" || message.StartsWith("Initializing XR Failed.", StringComparison.Ordinal))
            return new() { ["mode"] = "desktop" };
        if (message == "Initializing VRSDK.") return new() { ["mode"] = "vr" };
        if (message.StartsWith(hmd, StringComparison.Ordinal)) return new() { ["mode"] = "vr", ["hmd_model"] = message[hmd.Length..] };
        // The bracket after "Authentication" is obfuscated and changes between builds.
        if (message.StartsWith("[Authentication", StringComparison.Ordinal) && message.IndexOf(login, StringComparison.Ordinal) is > 0 and var at &&
            LogEvents.Player("", null, message[(at + login.Length)..]) is { PlayerId: { } id, PlayerName: { } name })
            return new() { ["user_id"] = id, ["user_name"] = name };
        if (message.StartsWith("VRCApplication: OnApplicationQuit at ", StringComparison.Ordinal) ||
            message.StartsWith("VRCApplication: HandleApplicationQuit at ", StringComparison.Ordinal))
            return new() { ["quit_at"] = loggedAt };
        return null;
    }

    private static JsonObject Info(PendingEntry pending)
    {
        var result = new JsonObject();
        var settings = pending.Kind == "settings_json";
        JsonObject? section = settings ? null : result;
        foreach (var line in pending.Continuations)
        {
            var field = line.TrimStart();
            if (settings && line.Length == field.Length && field.TrimEnd().EndsWith(':'))
            {
                section = new();
                result[field.TrimEnd()[..^1]] = section;
                continue;
            }
            var separator = field.IndexOf(':');
            if (section == null || separator <= 0) continue;
            var value = field[(separator + 1)..];
            section[field[..separator]] = value.StartsWith(' ') ? value[1..] : value;
        }
        return result;
    }
}
