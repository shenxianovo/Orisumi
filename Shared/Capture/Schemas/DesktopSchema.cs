using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class DesktopSchema
{
    public static StreamSchema For(string source) => source is "macos" or "windows"
        ? new("facts", source, Kinds) : throw new ArgumentOutOfRangeException(nameof(source));

    private static readonly KindSpec[] Kinds =
    [
        new("process", KindShape.State, 1, true, "mixed", "Process instance key",
            "Observed application process and platform attributes.", "Identity depends on visible process information.", [
                new("pid", "INTEGER", "Operating system process ID."),
                new("app_id", "TEXT", "Bundle ID or AUMID.", EmptyMeaning: "no app id"),
                new("app_name", "TEXT", "Application display name.", EmptyMeaning: "unnamed"),
                new("executable_path", "TEXT", "Executable file path.", EmptyMeaning: "none"),
                new("launched_at", "INTEGER", "Process start time.", Unit: "utc_ms"),
                new("policy", "TEXT", "macOS activation policy: regular, accessory or prohibited.", Channel: "applications"),
                new("on_taskbar", "INTEGER", "Windows process has a taskbar window (0/1).", Channel: "applications"),
                new("elevated", "INTEGER", "Windows token is elevated (0/1).")]),
        new("window", KindShape.State, 1, true, "mixed", "Focused window instance key",
            "Window during one continuous focus interval.", "Title availability depends on window access.", [
                new("process", "TEXT", "Owning process key.", Channel: "windows", EmptyMeaning: "none"),
                new("hwnd", "INTEGER", "Windows window handle."),
                new("title", "TEXT", "Observed window title.", Channel: "window_title", EmptyMeaning: "window has empty title")]),
        new("focus", KindShape.State, 1, true, "notify", "Singleton ''",
            "Foreground application and focused window.", "Application and window observations can arrive separately.", [
                new("process", "TEXT", "Foreground process key.", Channel: "applications", EmptyMeaning: "no foreground app"),
                new("window", "TEXT", "Focused window key.", Channel: "windows", EmptyMeaning: "no focused window")]),
        new("system", KindShape.State, 1, true, "mixed", "Singleton ''",
            "Desktop session, power, inactivity and time zone.", "Idle duration is sampled on activity transitions.", [
                new("locked", "INTEGER", "Session locked (0/1).", Channel: "screen_lock"),
                new("display_asleep", "INTEGER", "Display asleep (0/1).", Channel: "display_sleep"),
                new("asleep", "INTEGER", "System asleep (0/1).", Channel: "system_sleep"),
                new("user_active", "INTEGER", "Active user session (0/1).", Channel: "user_session"),
                new("afk_state", "TEXT", "Activity classification: active or idle.", Channel: "afk"),
                new("idle_ms", "INTEGER", "Time since last input.", Unit: "ms", Channel: "afk"),
                new("time_zone", "TEXT", "System time zone identifier.", Channel: "time_zone"),
                new("tz_kind", "TEXT", "Identifier family: iana or windows.", Channel: "time_zone")]),
        new("audio_session", KindShape.State, 1, true, "poll", "Audio process/session key",
            "Audio client identity and activity.", "Attribution can arrive after the initial sample.", [
                new("direction", "TEXT", "Input, output or both."),
                new("endpoint", "TEXT", "Windows audio endpoint ID."),
                new("endpoint_name", "TEXT", "Endpoint display name."),
                new("session_identifier", "TEXT", "WASAPI session identifier."),
                new("session_instance", "TEXT", "WASAPI session instance identifier."),
                new("object_id", "INTEGER", "CoreAudio object ID."),
                new("pid", "INTEGER", "Client process ID."),
                new("launched_at", "INTEGER", "Client process start time.", Unit: "utc_ms"),
                new("app_id", "TEXT", "Client bundle ID or AUMID."),
                new("app_name", "TEXT", "Client application name."),
                new("executable_path", "TEXT", "Client executable path."),
                new("elevated", "INTEGER", "Windows client token is elevated (0/1)."),
                new("process", "TEXT", "Attributed application process key.", EmptyMeaning: "unattributed"),
                new("input_active", "INTEGER", "Microphone active (0/1).", Channel: "microphone"),
                new("output_active", "INTEGER", "Audio output active (0/1).", Channel: "audio_output")]),
        new("camera", KindShape.State, 1, true, "poll", "Canonical camera device key",
            "Camera identity and observed running state.", "Windows enumerates device presence.", [
                new("uid", "TEXT", "Device UID or Windows interface ID."),
                new("instance_id", "TEXT", "Windows device instance ID."),
                new("object_id", "INTEGER", "macOS device object ID."),
                new("name", "TEXT", "Camera display name."),
                new("running", "INTEGER", "Camera running (0/1).", Channel: "camera")]),
        new("capability_access", KindShape.State, 1, true, "poll", "<capability>/<pkg|nonpkg>/<canonical_entry_key>",
            "Windows consent-store access record.", "Only registry entries exposed to the current user are visible.", [
                new("capability", "TEXT", "webcam or microphone."),
                new("is_packaged", "INTEGER", "Packaged application (0/1)."),
                new("entry_key", "TEXT", "Original registry entry name."),
                new("in_use", "INTEGER", "Capability currently in use (0/1)."),
                new("started_ft", "INTEGER", "Last use start, Windows FILETIME."),
                new("stopped_ft", "INTEGER", "Last use stop, Windows FILETIME.")], HasCleared: true),
        new("clock", KindShape.Event, 1, false, "notify", "", "Wall clock and monotonic clock sample.", "Sampled at startup and clock changes.", [
            new("event_kind", "TEXT", "Clock observation reason.", NotNull: true),
            new("monotonic_ns", "INTEGER", "Monotonic clock reading.", Unit: "ns", NotNull: true)], MinimalEnvelope: true),
        new("key_press", KindShape.Event, 1, false, "notify", "", "Key press at its observed start.", "Duration requires an observed release.", [
            new("code", "INTEGER", "Platform key code.", NotNull: true),
            new("scan_code", "INTEGER", "Windows scan code."),
            new("is_extended", "INTEGER", "Windows extended key flag."),
            new("mods", "INTEGER", "Modifiers at press; NULL when not recorded."),
            new("held_ms", "INTEGER", "Observed duration.", Unit: "ms")], MinimalEnvelope: true),
        new("mouse_press", KindShape.Event, 1, false, "notify", "", "Mouse button press at its observed start.", "Release and cursor position can be unknown.", [
            new("button", "INTEGER", "Platform button number.", NotNull: true),
            new("x", "REAL", "Press x coordinate."), new("y", "REAL", "Press y coordinate."),
            new("held_ms", "INTEGER", "Observed duration.", Unit: "ms"),
            new("up_x", "REAL", "Release x coordinate."), new("up_y", "REAL", "Release y coordinate.")], MinimalEnvelope: true)
    ];
}
