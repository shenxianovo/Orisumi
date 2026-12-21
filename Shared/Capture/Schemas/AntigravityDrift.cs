namespace Orisumi.Capture.Schemas;

public static partial class DriftSchemas
{
    public static DriftPolicy.Declared Antigravity { get; } = AntigravityDeclaration();

    private static DriftPolicy.Declared AntigravityDeclaration()
    {
        string[] step = ["step_index", "type", "source", "status", "model", "input_tokens", "cache_read_tokens",
            "output_tokens", "created_at", "content", "tool_calls", "error"];
        // Thinking is not collected; attached media follows the 2026-12-02 decision to leave images out.
        // Commands run by the assistant are GENERIC steps, kept as metadata without their results.
        // error_code repeats what the error text says.
        string[] skipped = ["thinking", "media", "exit_code", "error_code"];
        return new([
            new("step.type", "USER_INPUT", "Records user dialogue.", step, skipped) { ObjectPath = "step" },
            new("step.type", "PLANNER_RESPONSE", "Records planner dialogue and tool calls.", step, skipped) { ObjectPath = "step" },
            new("step.type", "ERROR_MESSAGE", "Records the error message.", step, skipped) { ObjectPath = "step" },
            new("step.type", "CHECKPOINT", "Records checkpoint content.", step, skipped) { ObjectPath = "step" },
            new("step.type", "GENERIC", "Records the step as metadata.", step, skipped) { ObjectPath = "step" },
            new("step.type", "SYSTEM_MESSAGE", "Records the step as metadata.", step, skipped) { ObjectPath = "step" },
        ], [
            new("step.tool_calls", ["name"], ["args"]),
            new("conversation_summaries", ["conversation_id", "parent_conversation_id", "title", "preview",
                "workspace_uris", "agent_name", "nesting_depth", "status", "step_count", "last_modified_time",
                "last_user_input_time", "killed"], ["app_data_dir", "battle_id", "group_id",
                "last_user_input_step_index", "not_fully_idle", "project_id", "raw_summary", "source", "winning_conversation_id"]),
        ], [new("conversation"), new("step", "step_type")]);
    }
}
