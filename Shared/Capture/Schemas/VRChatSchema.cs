using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class VRChatSchema
{
    public static StreamSchema Schema { get; } = new("facts", "vrchat", [
        new("launch", KindShape.State, 1, true, "replay", "log_name",
            "VRChat launch and its observed configuration.", "", [
                new("started_at", "INTEGER", "Start time from the log filename.", Unit: "utc_ms"),
                new("utc_offset_min", "INTEGER", "Local UTC offset at launch in minutes."),
                new("environment_json", "TEXT", "Environment information from the client."),
                new("settings_json", "TEXT", "Client settings grouped by section."),
                new("mode", "TEXT", "VR or desktop mode."),
                new("hmd_model", "TEXT", "Headset model."),
                new("user_id", "TEXT", "Signed-in account ID."),
                new("user_name", "TEXT", "Signed-in account display name."),
                new("quit_at", "INTEGER", "First application quit record.", Unit: "utc_ms")]),
        new("event", KindShape.Event, 1, false, "replay", "",
            "An occurrence in a VRChat output log.", "", [
                new("launch", "TEXT", "Log filename without its extension.", NotNull: true),
                new("line", "INTEGER", "First line of the entry, starting at one.", NotNull: true),
                new("kind", "TEXT", "Event kind.", NotNull: true),
                new("logged_at", "INTEGER", "Timestamp on the first line.", Unit: "utc_ms", NotNull: true),
                new("player_id", "TEXT", "Source player ID."),
                new("player_name", "TEXT", "Player display name."),
                new("location", "TEXT", "Current or destination instance."),
                new("content", "TEXT", "Kind-specific fields as JSON.")], MinimalEnvelope: true),
        new("source_file", KindShape.State, 1, true, "replay", "log_name",
            "Output log file lifecycle.", "", [
                new("path", "TEXT", "Observed source file path."),
                new("kind", "TEXT", "File lifecycle transition."),
                new("file_identity", "TEXT", "Physical file identity."),
                new("previous_offset", "INTEGER", "Last committed byte offset before transition."),
                new("observed_length", "INTEGER", "Observed file length in bytes.")]),
    ]);
}
