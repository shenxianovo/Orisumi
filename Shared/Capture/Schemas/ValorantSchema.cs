using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class ValorantSchema
{
    public static StreamSchema Schema { get; } = new("facts", "valorant", [
        new("event", KindShape.Event, 1, false, "replay", "",
            "A client log occurrence. A match can span launches, and a pregame may never reach the game.", "", [
                new("edition", "TEXT", "Client installation: cn (WeGame) or global (Riot).", NotNull: true),
                new("launch", "TEXT", "Edition and log opening time, shared with the rotated backup.", NotNull: true),
                new("line", "INTEGER", "One-based line in this launch's ShooterGame log.", NotNull: true),
                new("kind", "TEXT", "Client action, game flow, round, or result signal.", NotNull: true),
                new("logged_at", "INTEGER", "UTC line timestamp or log opening time with the header offset applied.", Unit: "utc_ms", NotNull: true),
                new("match_id", "TEXT", "Game or pregame ID from the client, when known."),
                new("party_id", "TEXT", "Party targeted by this action, not evidence of its membership."),
                new("content", "TEXT", "Selected fields as JSON. Map, mode and agent are internal names. Round numbers start at zero. Team comes from the client's team channel.")],
            MinimalEnvelope: true),
        new("source_file", KindShape.State, 1, true, "replay", "launch",
            "Location and lifecycle of a ShooterGame log across rotation.", "", [
                new("path", "TEXT", "Observed source file path."),
                new("kind", "TEXT", "File lifecycle transition."),
                new("file_identity", "TEXT", "Physical file identity."),
                new("previous_offset", "INTEGER", "Last committed byte offset before transition."),
                new("observed_length", "INTEGER", "Observed file length in bytes.")]),
    ]);
}
