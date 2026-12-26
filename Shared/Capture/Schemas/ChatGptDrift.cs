namespace Orisumi.Capture.Schemas;

public static partial class DriftSchemas
{
    public static DriftPolicy.Declared ChatGpt { get; } = new([
        new("author.role", "user", "User dialogue.", []),
        new("author.role", "assistant", "Assistant dialogue.", []),
        Variant.Ignore("author.role", "system", "Hidden context."),
        Variant.Ignore("author.role", "developer", "Hidden instructions."),
        Variant.Ignore("author.role", "tool", "Tool output."),
        new("content.content_type", "text", "Text message.", ["content_type", "parts"]),
        new("content.content_type", "multimodal_text", "Text and media.", ["content_type", "parts"]),
        Variant.Ignore("content.content_type", "thoughts", "Private reasoning."),
        Variant.Ignore("content.content_type", "reasoning_recap", "Reasoning summary."),
        new("part.content_type", "audio_transcription", "Voice transcript.", []),
        new("part.content_type", "image_asset_pointer", "Image reference.", []),
        Variant.Ignore("part.content_type", "real_time_user_audio_video_asset_pointer", "Use the transcript only."),
    ], [
        new("local_thread_catalog", ["thread_id", "display_title", "source_created_at", "source_updated_at", "source_kind", "conversation_origin"],
            ["host_id", "cwd", "source_detail", "model_provider", "git_branch", "observation_sequence", "missing_candidate",
                "thread_source", "source_recency_at", "pending_observed_title", "project_id", "trial_conversation_type", "chatgpt_async_status", "originator"]),
        new("conversation", ["conversation_id", "create_time", "update_time", "title", "conversation_origin", "is_archived",
            "current_node", "messages", "mapping", "page_info", "is_temporary_chat"],
            ["id", "moderation_results", "plugin_ids", "conversation_template_id", "gizmo_id", "gizmo_type", "is_starred",
             "safe_urls", "blocked_urls", "default_model_slug", "atlas_mode_enabled", "is_read_only", "voice", "async_status",
             "disabled_tool_ids", "is_do_not_remember", "memory_scope", "context_scopes", "sugar_item_id",
             "sugar_item_visible", "pinned_time", "is_study_mode", "owner", "sectioned_conversation", "context_truncation_continuation", "history_revision"]),
        new("message", ["id", "author", "create_time", "update_time", "content", "status", "end_turn", "metadata", "recipient", "channel"], ["weight"]),
    ], [new("conversation"), new("message")]);
}
