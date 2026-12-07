using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class AntigravitySchema
{
    public static StreamSchema Schema { get; } = new("facts", "antigravity", [
        new("conversation", KindShape.State, 1, true, "poll", "conversation_id",
            "Conversation summary sampled from the local database.", "", [
                new("parent_conversation", "TEXT", "Parent conversation.", EmptyMeaning: "root"),
                new("title", "TEXT", "Title.", EmptyMeaning: "untitled"),
                new("preview", "TEXT", "Preview.", EmptyMeaning: "empty"),
                new("workspace_uris", "TEXT", "Workspace URIs as stored in the summary."),
                new("agent_name", "TEXT", "Agent name.", EmptyMeaning: "none"),
                new("nesting_depth", "INTEGER", "Nesting depth."),
                new("status", "TEXT", "Status."),
                new("step_count", "INTEGER", "Step count."),
                new("last_modified_at", "INTEGER", "Last modified at.", Unit: "utc_ms"),
                new("last_user_input_at", "INTEGER", "Last user input at.", Unit: "utc_ms"),
                new("killed", "INTEGER", "Conversation killed flag (0/1).")]),
        new("step", KindShape.State, 1, false, "replay", "<conversation_id>/<step_index>",
            "Transcript step and subsequent revisions.", "", [
                new("conversation", "TEXT", "Conversation."),
                new("step_index", "INTEGER", "Step index."),
                new("source", "TEXT", "Source."),
                new("step_type", "TEXT", "Step type."),
                new("status", "TEXT", "Status."),
                new("created_at", "INTEGER", "Created at.", Unit: "utc_ms"),
                new("model", "TEXT", "Model."),
                new("input_tokens", "INTEGER", "Input tokens reported by the source."),
                new("cache_read_tokens", "INTEGER", "Cache read tokens."),
                new("output_tokens", "INTEGER", "Output tokens."),
                new("content", "TEXT", "Selected source content."),
                new("tool_calls_json", "TEXT", "Tool names in source order.", EmptyMeaning: "no tool calls"),
                new("error", "TEXT", "Error."),
                new("raw_zstd", "BLOB", "Zstandard-compressed dialogue JSON.")]),
        new("source_file", KindShape.State, 1, true, "replay", "conversation_id",
            "Conversation transcript file lifecycle.", "", [
                new("path", "TEXT", "Observed source file path."),
                new("kind", "TEXT", "File lifecycle transition."),
                new("file_identity", "TEXT", "Physical file identity."),
                new("previous_offset", "INTEGER", "Last committed byte offset before transition."),
                new("observed_length", "INTEGER", "Observed file length in bytes.")]),
    ]);
}
