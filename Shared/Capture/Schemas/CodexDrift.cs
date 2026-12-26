namespace Orisumi.Capture.Schemas;

public static partial class DriftSchemas
{
    public static DriftPolicy.Declared Codex { get; } = CodexDeclaration();

    private static DriftPolicy.Declared CodexDeclaration()
    {
        string[] envelope = ["type", "timestamp", "payload"];
        string[] item = ["type", "id", "call_id"];
        string[] timed = ["thread_id", "turn_id", "started_at_ms", "completed_at_ms", "item", "call_id"];
        string[] lifecycle = ["type", "thread_id", "turn_id", "started_at", "completed_at", "item", "call_id"];
        string[] search = ["query", "action", "status"];
        string[] ordinal = ["ordinal"];
        string[] responses = ["message", "reasoning", "custom_tool_call", "custom_tool_call_output", "function_call",
            "function_call_output", "agent_message"];
        return new([
            new("type", "session_meta", "Identifies the thread and its parent.", ["type", "payload"], ["ordinal", "timestamp"]),
            new("type", "turn_context", "Records turn settings and model attribution.", envelope, ordinal),
            new("type", "token_usage_record", "Reports usage for a response.", envelope, ordinal),
            new("type", "event_msg", "Carries turn transitions and completed items.", envelope, ordinal),
            new("type", "realtime_item", "Carries realtime session boundaries and transcript segments.", envelope, ordinal),
            new("type", "response_item", "Carries search calls.", envelope, ["ordinal", "metadata"]),
            Variant.Ignore("type", "world_state", "Session settings snapshot; model and cwd are in turn_context."),
            Variant.Ignore("type", "compacted", "Compaction is recorded by the ContextCompaction item."),
            Variant.Ignore("type", "inter_agent_communication_metadata", "Internal marker."),
            Variant.Ignore("event_msg.payload.type", "token_count", "Duplicates token_usage_record."),
            Variant.Ignore("event_msg.payload.type", "thread_settings_applied", "Session settings; model and cwd are in turn_context."),
            .. responses.Select(value => Variant.Ignore("response_item.payload.type", value, "Duplicates item_completed; reasoning is encrypted.")),
            Variant.Ignore("response_item.payload.type", "additional_tools", "Tool definitions."),
            Variant.Ignore("response_item.payload.type", "configuration_update", "Internal configuration."),
            .. new[] { "Reasoning", "SubAgentActivity", "CollabAgentToolCall", "ContextCompaction", "ImageView", "FunctionCallOutput" }
                .Select(value => new Variant("item_type", value, "Records the item type as metadata.", [])),

            new("event_msg.payload.type", "task_started", "Opens a turn.", lifecycle,
                ["collaboration_mode_kind", "model_context_window", "root_turn_id", "turn_attribution"]),
            new("event_msg.payload.type", "task_complete", "Completes a turn.", lifecycle,
                ["duration_ms", "error", "last_agent_message", "root_turn_id", "time_to_first_token_ms"]),
            new("event_msg.payload.type", "turn_aborted", "Marks a turn as aborted.", [.. lifecycle, "reason"], ["duration_ms", "root_turn_id"]),
            new("event_msg.payload.type", "item_completed", "Records a completed item.", ["type", .. timed], ["content_token_count"]),
            new("realtime_item.payload.type", "realtime_session_started", "Opens a realtime session.", ["type", "id", "realtime_session_id"]),
            new("realtime_item.payload.type", "transcript_segment", "Records the speaker and transcript.",
                ["type", "id", "realtime_session_id", "role", "text"]),
            new("realtime_item.payload.type", "realtime_session_closed", "Records the session outcome.",
                ["type", "id", "realtime_session_id", "outcome"]),
            new("realtime_item.transcript_segment.role", "user", "User speech.", []),
            new("realtime_item.transcript_segment.role", "assistant", "Assistant speech.", []),
            new("response_item.payload.type", "web_search_call", "Records a search from a response.",
                [.. item, .. search, "thread_id", "turn_id", "started_at_ms", "completed_at_ms", "internal_chat_message_metadata_passthrough"], ["encrypted_content"]),

            new("item_type", "UserMessage", "Retains user dialogue.", [.. item, "content"], ["client_id"]),
            new("item_type", "AgentMessage", "Retains agent dialogue.", [.. item, "content"], ["delivery", "phase", "questions"]),
            new("item.content.type", "text", "Retains message text.", ["type", "text"], ["text_elements"]),
            new("item.content.type", "Text", "Retains agent text.", ["type", "text"], ["text_elements"]),
            new("item.content.type", "local_image", "Retains a local image path.", ["type", "path"], ["detail"]),
            new("item.content.type", "image", "Retains the image position.", ["type"], ["url", "image_url", "detail", "data"]),
            new("item.content.type", "document", "Retains the document position and file reference.",
                ["type", "file_id", "path", "ref", "source"], ["url", "data"]),
            new("item_type", "CommandExecution", "Records command execution and failure output.",
                [.. item, "command", "cwd", "exit_code", "duration", "aggregated_output"],
                ["parsed_cmd", "plugin_id", "process_id", "script_path", "source", "status"]),
            new("item_type", "FileChange", "Records changed paths and change types.", [.. item, "changes"], ["status", "stderr", "stdout"]),
            new("item_type", "McpToolCall", "Records the tool, arguments and status.", [.. item, "server", "tool", "arguments", "status"],
                ["actionName", "appName", "connectorId", "duration", "environmentId", "error", "linkId", "pluginId", "readOnlyHint", "result"]),
            new("item_type", "WebSearch", "Records the search query and status.", [.. item, .. search]),
            new("item_type", "web_search_call", "Normalizes a search call to WebSearch.", [.. item, .. search]),
            new("item_type", "Sleep", "Records the sleep duration.", [.. item, "durationMs"]),
            new("item_type", "ImageGeneration", "Records image prompts and status.", [.. item, "prompt", "status", "revisedPrompt"]),
            new("item_type", "Extension", "Dispatches fields by extension kind.", [.. item, "kind"]),
            new("Extension.kind", "web.search", "Normalizes extension searches.", [.. item, "kind", .. search], ["results"]),
            new("Extension.kind", "clock.sleep", "Normalizes extension sleeps.", [.. item, "kind", "durationMs"]),
            new("Extension.kind", "image_gen.generation", "Normalizes extension image generation.",
                [.. item, "kind", "prompt", "status", "revisedPrompt"],
                ["failure", "generationId", "inputImages", "result", "savedPath", "transparentBackground"]),
        ], [
            new("session_meta.payload", ["id", "thread_id", "git", "source", "forked_from_id", "timestamp", "cwd", "originator"],
                ["account_scoped", "agent_nickname", "agent_path", "attached_thread", "base_instructions", "cli_version",
                "context_window", "creator_account_id", "creator_user_id", "forked_from_ordinal_exclusive", "history_base",
                "history_mode", "model_provider", "multi_agent_version", "parent_thread_id", "runtime_workspace_roots",
                "session_id", "subagent_history_start_ordinal", "thread_source"]),
            new("session_meta.git", ["branch", "commit_hash", "repository_url"]),
            new("session_meta.thread_spawn", ["parent_thread_id"], ["agent_nickname", "agent_path", "agent_role", "depth"]),
            new("turn_context.payload", [.. timed, "model", "cwd", "approval_policy", "sandbox_policy"],
                ["active_permission_profile", "approvals_reviewer", "collaboration_mode", "comp_hash", "cyber_access_program",
                "disabled_plugin_ids", "effort", "file_system_sandbox_policy", "multi_agent_version", "permission_profile",
                "realtime_active", "root_turn_id", "summary"]),
            new("token_usage_record.payload", ["thread_id", "turn_id", "response_id", "usage"],
                ["model", "root_turn_id", "session_id", "thread_token_usage", "turn_token_usage"]),
            new("token_usage_record.usage", ["input_tokens", "cached_input_tokens", "cache_write_input_tokens", "output_tokens",
                "reasoning_output_tokens", "total_tokens"]),
            new("WebSearch.action", ["query", "queries"], ["pattern", "type", "url"]),
            new("web_search_call.internal_chat_message_metadata_passthrough", ["turn_id"]),
            new("threads", ["id", "name", "archived", "is_pinned"], ["agent_nickname", "agent_path", "agent_role", "approval_mode",
                "archived_at", "attached_thread_parent_id", "cli_version", "created_at", "created_at_ms", "creator_account_id",
                "creator_user_id", "cwd", "daybreak_enabled", "first_user_message", "git_branch", "git_origin_url", "git_sha",
                "has_user_event", "history_mode", "memory_mode", "model", "model_provider", "originator", "preview", "project_id",
                "reasoning_effort", "recency_at", "recency_at_ms", "rollout_path", "sandbox_policy", "section_entered_at_ms",
                "section_position", "source", "thread_section_id", "thread_source", "title", "tokens_used", "updated_at",
                "updated_at_ms"]),
        ], [new("thread"), new("turn"), new("item", "kind"), new("usage")]);
    }
}
