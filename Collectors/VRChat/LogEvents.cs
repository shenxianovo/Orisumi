using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orisumi.Capture.Segments;

namespace Orisumi.Collectors.VRChat;

internal sealed record LogEvent(string Kind, string? Location, string? PlayerName = null, string? PlayerId = null, JsonObject? Content = null);

internal static partial class LogEvents
{
    private static string? After(this string text, string prefix) =>
        text.StartsWith(prefix, StringComparison.Ordinal) ? text[prefix.Length..] : null;

    private static JsonObject Content(string field, string? value) => new() { [field] = value };

    internal static LogEvent? Parse(string message, ParserState state, DriftProbe drift)
    {
        var behaviour = message.After("[Behaviour] ");
        var location = state.Location;
        if (behaviour != null)
        {
            if (behaviour.After("Entering Room: ") is { } world)
            {
                state.WorldName = world;
                return null;
            }
            if (behaviour.After("Destination requested: ") is { } requested)
                return new("destination", requested, Content: Content("stage", "requested"));
            if (behaviour.After("Destination set: ") is { } set)
                return new("destination", set, Content: Content("stage", "set"));
            if (behaviour.After("Joining ") is { } target && !target.StartsWith("or Creating Room: ", StringComparison.Ordinal)
                && !target.StartsWith("friend: ", StringComparison.Ordinal))
            {
                state.Location = target;
                state.LeftLocation = null;
                return new("joining", target, Content: Content("world_name", state.WorldName));
            }
            if (behaviour == "Finished entering world.") return new("entered", location);
            if (behaviour == "OnLeftRoom")
            {
                state.Location = null;
                state.LeftLocation = location;
                return new("left_room", location);
            }
            if (behaviour.After("OnPlayerJoined ") is { } joined) return Player("player_joined", location, joined);
            if (behaviour.After("OnPlayerLeft ") is { } left) return Player("player_left", location ?? state.LeftLocation, left);
            if (behaviour.After("Microphone device changing to '") is { Length: > 1 } device && device.EndsWith('\''))
            {
                // VRChat repeats the current device on every room join; only a different device is a change.
                if (device[..^1] == state.Microphone) return null;
                state.Microphone = device[..^1];
                return new("microphone", location, Content: Content("device", state.Microphone));
            }
            if (behaviour.After("Switching ") is { } change)
            {
                var (name, avatar) = SplitLast(change, " to avatar ");
                if (avatar != null) return new("avatar_changed", location, name, Content: Content("avatar", avatar));
            }
        }

        if (behaviour?.StartsWith("Failed to join instance ", StringComparison.Ordinal) == true ||
            (behaviour ?? message) == "Master is not sending any events! Moving to a new instance.")
            return new("join_failed", location, Content: Content("message", message));
        if (message.After("[Network Processing] RPC invoked SwitchAvatar on AvatarPedestal for ") is { } pedestal)
            return new("avatar_pedestal", location, pedestal);
        if (message.After("[VRC Camera] Took screenshot to: ") is { } path)
            return new("screenshot", location, Content: Content("path", path));
        if (message.StartsWith("[StickersManager] User ", StringComparison.Ordinal))
        {
            if (Sticker().Match(message) is { Success: true } sticker)
                return new("sticker", location, sticker.Groups["name"].Value, sticker.Groups["id"].Value,
                    Content("inventory_id", sticker.Groups["inventory"].Value));
            if (message.Contains(" spawned sticker ", StringComparison.Ordinal)) drift.Broken("sticker");
        }
        if (message.Contains("[Behaviour] Instantiated a (Clone [", StringComparison.Ordinal) &&
            message.Contains("] Portals/PortalInternalDynamic)", StringComparison.Ordinal))
            return new("portal_spawned", location);
        if (message.StartsWith("[ModerationManager] A vote kick has been initiated against ", StringComparison.Ordinal) ||
            message.StartsWith("[ModerationManager] Vote to kick ", StringComparison.Ordinal) ||
            message.StartsWith("[ModerationManager] This instance will be reset in ", StringComparison.Ordinal) ||
            behaviour?.StartsWith("Received executive message: ", StringComparison.Ordinal) == true)
            return new("moderation", location, Content: Content("message", message));
        return Video(message, location, drift);
    }

    [GeneratedRegex(@"^\[StickersManager\] User (?<id>usr_[^ ]+) \((?<name>.+)\) spawned sticker (?<inventory>inv_[\w-]+)")]
    private static partial Regex Sticker();

    internal static LogEvent Player(string kind, string? location, string player)
    {
        var (name, id) = SplitLast(player, " (");
        return id != null && id.StartsWith("usr_", StringComparison.Ordinal) && id.EndsWith(')')
            ? new(kind, location, name, id[..^1]) : new(kind, location, player);
    }

    private static (string Left, string? Right) SplitLast(string value, string separator)
    {
        var index = value.LastIndexOf(separator, StringComparison.Ordinal);
        return index < 0 ? (value, null) : (value[..index], value[(index + separator.Length)..]);
    }

    private static LogEvent? Video(string message, string? location, DriftProbe drift)
    {
        if (message.StartsWith("[Video Playback] ERROR: ", StringComparison.Ordinal) ||
            message.StartsWith("[AVProVideo] Error: ", StringComparison.Ordinal) ||
            message.Contains("Attempted to play an untrusted URL", StringComparison.Ordinal))
            return new("video_error", location, Content: Content("message", message));
        var quoted = message.After("[Video Playback] Attempting to resolve URL '") ?? message.After("[Video Playback] Resolving URL '");
        if (quoted != null && quoted.EndsWith('\'')) return new("video", location, Content: Content("url", quoted[..^1]));
        if (quoted != null) drift.Broken("video.url");
        if (message.After("[USharpVideo] Started video load for URL: ") is { } load)
        {
            var (url, name) = SplitLast(load, ", requested by ");
            if (name != null) return new("video", location, name, Content: Content("url", url));
        }
        if (message.After("User ") is { } added)
        {
            var (name, url) = SplitLast(added, " added URL ");
            if (url != null) return new("video", location, name, Content: Content("url", url));
        }
        return null;
    }

    internal static string? NotificationAction(string message)
    {
        message = message.After("[API] ") ?? message;
        if (message.StartsWith("Received Notification: <", StringComparison.Ordinal)) return "received";
        if (message.StartsWith("AcceptNotification for notification:<", StringComparison.Ordinal)) return "accepted";
        if (message.StartsWith("AnswerNotification for notification:<", StringComparison.Ordinal)) return "answered";
        return null;
    }

    [GeneratedRegex("""<Notification from username:(?<name>.*?), sender user id:(?<sender>.*?) to .*? of type: (?<type>.*?), id: (?<id>.*?), created at: (?<date>.*?) UTC, details: \{\{(?<details>.*?)\}\}, type:.*?, m seen:[^,]*, message: \x22""")]
    private static partial Regex NotificationFields();

    internal static LogEvent? Notification(string message, string action, string? location)
    {
        var fields = NotificationFields().Match(message);
        if (!fields.Success || !DateTimeOffset.TryParseExact(fields.Groups["date"].Value, "MM/dd/yyyy HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var created)) return null;
        var body = message[(fields.Index + fields.Length)..];
        if (body.EndsWith("\">", StringComparison.Ordinal)) body = body[..^2];
        // System notifications carry a non-account sender ID; keep it out of player_id.
        var sender = Nonempty("sender");
        var account = sender?.StartsWith("usr_", StringComparison.Ordinal) == true;
        var content = new JsonObject
        {
            ["action"] = action, ["type"] = fields.Groups["type"].Value, ["id"] = fields.Groups["id"].Value,
            ["created_at"] = created.ToUnixTimeMilliseconds(), ["details"] = fields.Groups["details"].Value, ["message"] = body,
        };
        if (sender != null && !account) content["sender_id"] = sender;
        return new("notification", location, Nonempty("name"), account ? sender : null, content);

        string? Nonempty(string group) => fields.Groups[group].Value is { Length: > 0 } value ? value : null;
    }
}
