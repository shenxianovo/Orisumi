using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class ClaudeSchema
{
    public static StreamSchema Schema { get; } = new("facts", "claude", [
        new("session", KindShape.State, 1, true, "replay", "session_id",
            "Session lineage, observed titles and client version.", "", [
                new("parent_session", "TEXT", "Parent session.", EmptyMeaning: "root session"),
                new("derived_from", "TEXT", "Earlier sessions this one continues, direct and indirect in no fixed order, as a JSON array of {id, via}; via is clear, compact, fork or subprocess."),
                new("client_version", "TEXT", "Claude Code version that wrote the main transcript."),
                new("custom_title", "TEXT", "Custom title.", EmptyMeaning: "unset"),
                new("ai_title", "TEXT", "Automatically generated session title.", EmptyMeaning: "unset")]),
        new("pull_request", KindShape.State, 1, true, "replay", "<session_id>/<url>",
            "Pull requests a session was linked to, each recorded once per session.", "", [
                new("session", "TEXT", "Session."),
                new("url", "TEXT", "Pull request URL."),
                new("repository", "TEXT", "Repository as owner/name."),
                new("number", "INTEGER", "Pull request number."),
                new("linked_at", "INTEGER", "First linked at.", Unit: "utc_ms")]),
        new("event", KindShape.Event, 1, false, "replay", "",
            "Transcript event and selected message or tool metadata.", "", [
                new("session", "TEXT", "Session.", NotNull: true),
                new("uuid", "TEXT", "Event UUID.", NotNull: true),
                new("parent_uuid", "TEXT", "Previous event UUID.", EmptyMeaning: "chain root"),
                new("row_type", "TEXT", "Row type."),
                new("block_type", "TEXT", "Block type."),
                new("created_at", "INTEGER", "Created at.", Unit: "utc_ms"),
                new("cwd", "TEXT", "Working directory."),
                new("git_branch", "TEXT", "Git branch."),
                new("entrypoint", "TEXT", "Entrypoint."),
                new("response_id", "TEXT", "Model response ID."),
                new("prompt_source", "TEXT", "Prompt source."),
                new("permission_mode", "TEXT", "Permission mode."),
                new("tool_use_id", "TEXT", "Tool invocation ID."),
                new("is_sidechain", "INTEGER", "Sidechain or subagent event (0/1).", NotNull: true),
                new("agent_id", "TEXT", "Subagent ID."),
                new("content", "TEXT", "Selected source content."),
                new("raw_zstd", "BLOB", "Zstandard-compressed dialogue JSON."),
                new("src", "TEXT", "Source file and line number.")], MinimalEnvelope: true),
        new("usage", KindShape.Event, 1, false, "replay", "",
            "Response token totals as reported by streaming chunks.", "", [
                new("session", "TEXT", "Session.", NotNull: true),
                new("response_id", "TEXT", "Model response ID.", NotNull: true),
                new("recorded_at", "INTEGER", "Recorded at.", Unit: "utc_ms"),
                new("model", "TEXT", "Model."),
                new("input_tokens", "INTEGER", "Reported input tokens including cached tokens."),
                new("cache_read_tokens", "INTEGER", "Cache read tokens."),
                new("cache_write_tokens", "INTEGER", "Cache write tokens."),
                new("output_tokens", "INTEGER", "Output tokens."),
                new("reasoning_tokens", "INTEGER", "Reasoning tokens.")], MinimalEnvelope: true),
        new("source_file", KindShape.State, 1, true, "replay", "source_id",
            "Transcript file lifecycle.", "", [
                new("path", "TEXT", "Observed source file path."),
                new("kind", "TEXT", "File lifecycle transition."),
                new("file_identity", "TEXT", "Physical file identity."),
                new("previous_offset", "INTEGER", "Last committed byte offset before transition."),
                new("observed_length", "INTEGER", "Observed file length in bytes.")]),
    ]);
}
