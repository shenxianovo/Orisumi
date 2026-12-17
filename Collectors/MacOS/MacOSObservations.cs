using System.Text.Json;
using Orisumi.Capture.Segments;

namespace Orisumi.Collectors.MacOS;

internal sealed class MacOSObservations
{
    private readonly Dictionary<long, long> pendingInput = [];
    private readonly Dictionary<long, (long At, double X, double Y, long Epoch)> mouseDown = [];
    private readonly Dictionary<string, string> cameras = [];
    private readonly Dictionary<string, Dictionary<string, object?>> processMeta = [];
    private readonly HashSet<string> unavailableChannels = [];
    private string? focus;
    private long windowSequence;
    private long inputEpoch;
    private bool started;

    internal void Write(SegmentRound round, JsonElement batch)
    {
        var items = batch.EnumerateArray().ToArray();
        if (items.Length == 0) return;

        // Swift emits recovery snapshots (applications/media) immediately before channel(available=true) in the
        // same batch. Emit those recovery channel transitions first so the recovery baseline is not masked.
        var promotedChannels = new HashSet<int>();
        var seenUnavailable = new HashSet<string>(unavailableChannels, StringComparer.Ordinal);
        var promotedThisBatch = new Dictionary<int, List<int>>(); // targetEventIndex -> channelEventIndices to emit first
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (item.GetProperty("type").GetString() != "channel") continue;
            var ch = item.GetProperty("channel").GetString()!;
            var avail = item.GetProperty("available").ValueKind != JsonValueKind.Null && item.GetProperty("available").GetBoolean();
            if (!avail) { seenUnavailable.Add(ch); continue; }
            if (!seenUnavailable.Remove(ch)) continue;
            // Find the first observation in this batch after any earlier available=0 for `ch` that writes a field of `ch`.
            var earliest = -1;
            for (var j = i - 1; j >= 0; j--)
            {
                var prev = items[j];
                var pt = prev.GetProperty("type").GetString();
                if (pt == "channel" && prev.GetProperty("channel").GetString() == ch) break;
                if (BelongsToChannel(prev, ch)) earliest = j;
            }
            if (earliest >= 0)
            {
                promotedChannels.Add(i);
                if (!promotedThisBatch.TryGetValue(earliest, out var list)) promotedThisBatch[earliest] = list = [];
                list.Add(i);
            }
        }

        for (var i = 0; i < items.Length; i++)
        {
            if (!started && items[i].GetProperty("type").GetString() != "schema_broken")
            {
                var firstAt = items[i].GetProperty("at").GetInt64();
                foreach (var table in new[] { "window", "focus", "process", "audio_session", "camera" })
                    foreach (var key in round.GetStates(table).Keys)
                        round.WriteState(table, key, "gone", firstAt, "interrupted");
                started = true;
            }
            if (promotedThisBatch.TryGetValue(i, out var ready))
                foreach (var chIndex in ready) Observe(round, items[chIndex]);
            if (promotedChannels.Contains(i)) continue;
            Observe(round, items[i]);
        }
    }

    internal void Finish(SegmentRound round, long through)
    {
        if (pendingInput.Count != 0) throw new InvalidDataException("macOS observer stopped with incomplete input events");
        FlushMouse(round);
        if (focus != null)
        {
            round.WriteState("window", focus, "gone", through, "stopped");
            round.WriteState("focus", "", "gone", through, "stopped");
            focus = null;
        }
    }

    private static bool BelongsToChannel(JsonElement e, string channel) => (e.GetProperty("type").GetString(), channel) switch
    {
        ("application" or "policy", "applications") => true,
        ("workspace", "applications") => e.TryGetProperty("kind", out var k) && k.GetString() is "snapshot" or "activated",
        ("media_presence", "camera") => e.GetProperty("media").GetString() == "camera_device",
        ("media_presence", "microphone" or "audio_output") => e.GetProperty("media").GetString() == "audio_process" &&
            e.TryGetProperty("values", out var v) && v.ValueKind == JsonValueKind.Object && v.TryGetProperty(channel, out _),
        ("media_state", _) => e.GetProperty("channel").GetString() == channel,
        _ => false
    };

    private void Observe(SegmentRound round, JsonElement e)
    {
        string? Text(string name) => e.GetProperty(name).GetString();
        long? Number(string name) => e.GetProperty(name) is { ValueKind: JsonValueKind.Number } n ? n.GetInt64() : null;
        bool? Flag(string name) => e.GetProperty(name) is { ValueKind: JsonValueKind.Null } ? null : e.GetProperty(name).GetBoolean();
        string? Id(string name) => Text(name) is { } handle ? $"{round.RunId}:{handle}" : null;
        var at = e.GetProperty("at").GetInt64();
        var type = Text("type");
        var kind = e.TryGetProperty("kind", out var k) ? k.GetString() : type;
        long? obs = null;
        void Set(string table, string key, Dictionary<string, object?> values)
        {
            var seq = round.WriteState(table, key, "set", at, kind, values,
                values.Where(p => p.Value == null).Select(p => p.Key), obsSeq: obs);
            obs ??= seq;
        }
        void EndFocus()
        {
            if (focus != null) obs = round.WriteState("window", focus, "gone", at, kind);
            focus = null;
        }
        long tokenEpoch = inputEpoch;
        if (type is "keyboard" or "mouse" && !pendingInput.Remove(e.GetProperty("input").GetInt64(), out tokenEpoch))
            throw new InvalidDataException("macOS input event has no start");

        switch (type)
        {
            case "schema_broken":
                var path = Text("path");
                if (path is "responsibility_symbol" or "screen_lock.value" or "screen_lock.key")
                    new DriftProbe(round, path, observedAt: at).Broken(path);
                break;
            case "process":
                var processKey = Id("instance")!;
                var meta = new Dictionary<string, object?> { ["pid"] = Number("pid"), ["app_id"] = Text("bundle"),
                    ["app_name"] = Text("name"), ["launched_at"] = Number("launched") };
                processMeta[processKey] = meta;
                Set("process", processKey, meta);
                break;
            case "application" when kind == "disappeared":
                var goneProcess = Id("instance")!;
                round.WriteState("process", goneProcess, "gone", at, kind);
                processMeta.Remove(goneProcess);
                break;
            case "application" or "policy":
                var appKey = Id("instance")!;
                Dictionary<string, object?> appFields;
                if (round.GetState("process", appKey) == null && processMeta.TryGetValue(appKey, out var saved))
                    appFields = new Dictionary<string, object?>(saved) { ["policy"] = Text("policy") };
                else
                    appFields = new Dictionary<string, object?> { ["policy"] = Text("policy") };
                Set("process", appKey, appFields);
                break;
            case "workspace":
                switch (kind)
                {
                    case "snapshot" or "activated": Set("focus", "", new() { ["process"] = Id("instance") ?? "" }); break;
                    case "sleep" or "wake": Set("system", "", new() { ["asleep"] = kind == "sleep" }); break;
                    case "session_active" or "session_inactive": Set("system", "", new() { ["user_active"] = kind == "session_active" }); break;
                    default: throw new InvalidDataException($"Unknown workspace event: {kind}");
                }
                break;
            case "screen_lock" or "display_sleep":
                Set("system", "", new() { [type == "screen_lock" ? "locked" : "display_asleep"] = Flag("value") });
                break;
            case "afk":
                Set("system", "", new() { ["afk_state"] = Text("state"), ["idle_ms"] = Number("idle") });
                break;
            case "time_zone":
                var zone = Text("zone");
                var fields = new Dictionary<string, object?> { ["time_zone"] = zone };
                if (zone != null) fields["tz_kind"] = "iana";
                Set("system", "", fields);
                break;
            case "window" when kind == "title_changed":
                if (focus != null) Set("window", focus, new() { ["title"] = Text("title") });
                break;
            case "window":
                EndFocus();
                var hasWindow = Flag("hasWindow");
                if (hasWindow == true)
                {
                    focus = $"{round.RunId}:{++windowSequence}";
                    Set("window", focus, new() { ["process"] = Id("instance") ?? "", ["title"] = Text("title") });
                }
                Set("focus", "", new() { ["window"] = hasWindow == false ? "" : focus });
                break;
            case "channel":
                var channel = Text("channel")!;
                var available = Flag("available") == true;
                if (available) unavailableChannels.Remove(channel);
                else unavailableChannels.Add(channel);
                round.WriteChannel(at, channel, available ? 1 : 0, reason: Text("reason"));
                if (!available && channel == "input")
                {
                    FlushMouse(round);
                    inputEpoch++;
                }
                if (!available && channel == "windows") EndFocus();
                if (!available && channel == "applications")
                    foreach (var key in round.GetStates("process").Keys)
                        round.WriteState("process", key, "gone", at, Text("reason") ?? "interrupted");
                if (!available && channel is "microphone" or "audio_output" && Text("reason") != "listener_unavailable")
                    foreach (var key in round.GetStates("audio_session").Keys)
                        round.WriteState("audio_session", key, "gone", at, Text("reason") ?? "interrupted");
                break;
            case "method": round.WriteChannel(at, Text("channel")!, mode: Text("mode")); break;
            case "permission": round.WriteCoverage(Text("permission")!, "permission", at, at, kind!); break;
            case "read_failure": round.WriteCoverage(Text("scope") ?? "macos", "read", at, at, "read_failed", Text("error")); break;
            case "clock":
                round.WriteEvent("clock", at, new Dictionary<string, object?> { ["event_kind"] = kind, ["monotonic_ns"] = Number("monotonic") });
                break;
            case "input_start":
                if (!pendingInput.TryAdd(e.GetProperty("input").GetInt64(), inputEpoch)) throw new InvalidDataException("duplicate input start");
                break;
            case "keyboard":
                round.WriteEvent("key_press", at, new Dictionary<string, object?> { ["code"] = Number("key"), ["mods"] = Number("modifiers"),
                    ["held_ms"] = e.TryGetProperty("released", out _) && Number("released") is long r ? Math.Max(0, r - at) : null }, eventAtUtcMs: at);
                break;
            case "mouse":
                var button = e.GetProperty("button").GetInt64();
                var x = e.GetProperty("x").GetDouble();
                var y = e.GetProperty("y").GetDouble();
                if (mouseDown.Remove(button, out var down))
                    WriteMouse(round, button, down, kind == "button_up" && down.Epoch == tokenEpoch ? (at, x, y) : null);
                if (kind == "button_down")
                {
                    // A button_down buffered from before an input interruption must not pair with a post-recovery up.
                    if (tokenEpoch != inputEpoch) WriteMouse(round, button, (at, x, y, tokenEpoch), null);
                    else mouseDown.Add(button, (at, x, y, tokenEpoch));
                }
                break;
            case "audio_link":
                round.WriteState("audio_session", Id("instance")!, "set", at, "link",
                    new Dictionary<string, object?> { ["process"] = Id("application") });
                break;
            case "camera_reset":
                foreach (var key in round.GetStates("camera").Keys)
                    round.WriteState("camera", key, "gone", at, "camera_reset");
                cameras.Clear();
                break;
            case "media_presence":
                var camera = Text("media") switch
                {
                    "camera_device" => true, "audio_process" => false,
                    var other => throw new InvalidDataException($"Unknown media type: {other}")
                };
                var handle = Id("instance")!;
                var table = camera ? "camera" : "audio_session";
                if (kind == "disappeared")
                {
                    round.WriteState(table, camera ? cameras[handle] : handle, "gone", at, kind);
                    if (camera) cameras.Remove(handle);
                    break;
                }
                var mediaFields = camera
                    ? new Dictionary<string, object?> { ["uid"] = Text("uid"), ["object_id"] = Number("object"), ["name"] = Text("name") }
                    : new Dictionary<string, object?> { ["direction"] = "both", ["object_id"] = Number("object"), ["pid"] = Number("pid"),
                        ["app_id"] = Text("bundle"), ["process"] = Id("application") ?? "", ["executable_path"] = Text("path") };
                if (camera) cameras[handle] = Text("uid") is { Length: > 0 } uid ? uid : handle;
                foreach (var p in e.GetProperty("values").EnumerateObject())
                    mediaFields[MediaField(p.Name)] = p.Value.ValueKind == JsonValueKind.Null ? null : p.Value.GetBoolean();
                Set(table, camera ? cameras[handle] : handle, mediaFields);
                break;
            case "media_state":
                var ch = Text("channel")!;
                var id = Id("instance")!;
                Set(ch == "camera" ? "camera" : "audio_session", ch == "camera" ? cameras[id] : id,
                    new() { [MediaField(ch)] = Flag("value") });
                break;
            default: throw new InvalidDataException($"Unknown macOS observation: {type}");
        }
    }

    private static string MediaField(string channel) => channel switch
    {
        "camera" => "running", "microphone" => "input_active", "audio_output" => "output_active",
        _ => throw new InvalidDataException($"Unknown media channel: {channel}")
    };

    private void FlushMouse(SegmentRound round)
    {
        foreach (var (button, down) in mouseDown) WriteMouse(round, button, down, null);
        mouseDown.Clear();
    }

    private static void WriteMouse(SegmentRound round, long button, (long At, double X, double Y, long Epoch) down, (long At, double X, double Y)? up) =>
        round.WriteEvent("mouse_press", down.At, new Dictionary<string, object?> { ["button"] = button, ["x"] = down.X, ["y"] = down.Y,
            ["held_ms"] = up is { } release ? Math.Max(0, release.At - down.At) : null, ["up_x"] = up?.X, ["up_y"] = up?.Y }, eventAtUtcMs: down.At);
}
