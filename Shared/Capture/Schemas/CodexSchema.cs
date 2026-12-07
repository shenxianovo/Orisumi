using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class CodexSchema
{
    public static StreamSchema Schema { get; } = new("facts", "codex", [
        new("thread", KindShape.State, 1, true, "mixed", "thread_id",
            "Thread lineage, rollout metadata and sampled application state.", "", [
                new("created_at", "INTEGER", "Created at.", Unit: "utc_ms"),
                new("cwd", "TEXT", "Working directory."),
                new("git_branch", "TEXT", "Git branch."),
                new("git_sha", "TEXT", "Git commit SHA."),
                new("git_origin_url", "TEXT", "Git remote URL."),
                new("source", "TEXT", "Source."),
                new("originator", "TEXT", "Originator."),
                new("parent_thread", "TEXT", "Parent thread.", EmptyMeaning: "root thread"),
                new("name", "TEXT", "Name.", EmptyMeaning: "unnamed"),
                new("archived", "INTEGER", "Archived."),
                new("pinned", "INTEGER", "Pinned.")]),
        new("turn", KindShape.State, 1, false, "replay", "<thread_id>/<turn_id>",
            "Turn lifecycle and execution context.", "", [
                new("thread", "TEXT", "Thread."),
                new("started_at", "INTEGER", "Started at.", Unit: "utc_ms"),
                new("ended_at", "INTEGER", "Ended at.", Unit: "utc_ms"),
                new("status", "TEXT", "Status."),
                new("context_json", "TEXT", "Selected turn settings as JSON.")]),
        new("item", KindShape.Event, 1, false, "replay", "",
            "Rollout event and selected item content.", "", [
                new("thread", "TEXT", "Thread.", NotNull: true),
                new("turn_id", "TEXT", "Turn ID."),
                new("kind", "TEXT", "Source record kind.", NotNull: true),
                new("item_id", "TEXT", "Rollout item ID."),
                new("item_type", "TEXT", "Item type."),
                new("call_id", "TEXT", "Tool call ID."),
                new("recorded_at", "INTEGER", "Recorded at.", Unit: "utc_ms"),
                new("started_at", "INTEGER", "Started at.", Unit: "utc_ms"),
                new("completed_at", "INTEGER", "Completed at.", Unit: "utc_ms"),
                new("content", "TEXT", "Selected source content."),
                new("raw_zstd", "BLOB", "Zstandard-compressed dialogue JSON."),
                new("src", "TEXT", "Source file and line number.")], MinimalEnvelope: true),
        new("usage", KindShape.Event, 1, false, "replay", "",
            "First usage report per thread and response.", "", [
                new("thread", "TEXT", "Thread.", NotNull: true),
                new("turn_id", "TEXT", "Turn ID."),
                new("response_id", "TEXT", "Model response ID.", NotNull: true),
                new("recorded_at", "INTEGER", "Recorded at.", Unit: "utc_ms"),
                new("model", "TEXT", "Model."),
                new("input_tokens", "INTEGER", "Input tokens reported by the source."),
                new("cache_read_tokens", "INTEGER", "Cache read tokens."),
                new("cache_write_tokens", "INTEGER", "Cache write tokens."),
                new("output_tokens", "INTEGER", "Output tokens."),
                new("reasoning_tokens", "INTEGER", "Reasoning tokens."),
                new("total_tokens", "INTEGER", "Total tokens.")], MinimalEnvelope: true),
        new("source_file", KindShape.State, 1, true, "replay", "rollout_name",
            "Rollout file lifecycle.", "", [
                new("path", "TEXT", "Observed source file path."),
                new("kind", "TEXT", "File lifecycle transition."),
                new("file_identity", "TEXT", "Physical file identity."),
                new("previous_offset", "INTEGER", "Last committed byte offset before transition."),
                new("observed_length", "INTEGER", "Observed file length in bytes.")]),
    ]);
}
