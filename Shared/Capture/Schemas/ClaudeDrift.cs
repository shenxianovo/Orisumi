namespace Orisumi.Capture.Schemas;

public static partial class DriftSchemas
{
    public static DriftPolicy.Declared Claude { get; } = ClaudeDeclaration();

    private static DriftPolicy.Declared ClaudeDeclaration()
    {
        string[] session = ["type", "sessionId", "parentSessionId"];
        string[] entry = [.. session, "uuid", "parentUuid", "timestamp", "cwd", "gitBranch", "entrypoint",
            "isSidechain", "agentId", "isMeta", "message", "version"];
        // Request bookkeeping, rendering, attribution, queueing and retries. Undecided keys stay undeclared.
        string[] internals = ["userType", "slug", "session_id", "sessionKind", "dataFlowOn", "toolLimits"];
        // promptSource and entrypoint already say how a prompt was entered and in which client.
        // appContinue marks a prompt the desktop app wrote itself; the same line also says hostSaysNotTyped.
        string[] userKeys = [.. internals, "acceptedSuggestion", "appContinue", "bashEditDiff", "brief", "clientPlatform", "imagePasteIds", "invokedSkill",
            "isVisibleInTranscriptOnly", "mayBeFromLink", "mcpCallNotReadOnly", "mcpMeta", "mergedSendUuids", "ownNote", "promptId",
            "queuePriority", "queueSkipAttachments", "queueSkipSlashCommands", "queueTranscriptOnly", "refusedMessageId",
            "retractedMessageUuids", "retractedWireUuids", "rowSource", "sandboxed", "scheduledFireId", "scheduledTaskId",
            "sentAtMs", "serverClassifierContext", "sourceToolAssistantUUID", "sourceToolUseID", "summarizedTurnPromptUuids",
            "textAuthors", "toolCallEnded", "toolRefusal", "toolResultFileRefusal", "toolResultParts", "toolResultRemedy", "toolResultScreened",
            "toolResultWriteKind", "toolUseResult",
            "turnAttributionKey", "turnCompanion", "turnOrigin", "turnPosition", "turnPromptId", "wakeupSource", "wakeupText"];
        string[] assistantKeys = [.. internals, "entrypointInherited", "advisorModel", "apiBlockIndex", "apiErrorParams", "apiErrorStatus",
            "apiErrorType", "attributionAgent", "attributionMcpServer", "attributionMcpTool", "attributionPlugin", "attributionSkill",
            "effort", "error", "failedResponseHadNoToolCall",
            "isAbortedMidStream", "isApiErrorMessage", "isUnmetered", "madeBy", "perTurnEffort", "promptCacheRequested",
            "quotaLimits", "requestId", "requestRef", "requestSessionId", "requestedModel", "serverClassifierRequest",
            "staysIfReplyIsCut", "streamCutCause", "supersedesLimitRefusals", "supersedesUuids", "thinkingDisplay",
            "thinkingDurationMs", "toolInputStreamMs", "truncatedAfterOutput", "wireIngestContext", "wireToolInputs"];
        string[] systemKeys = [.. internals, "entrypointInherited", "bashEditDiff", "commandRun", "compactMetadata", "content", "cron", "cronKind", "durationMs",
            "error", "failedHookErrorIndexes", "hasOutput", "hookAdditionalContext", "hookCount", "hookErrors", "hookInfos",
            "isDisplayOnly", "level", "logicalParentUuid", "maxRetries", "messageCount",
            "pendingBackgroundAgentCount", "preventedContinuation", "prompt", "retryAttempt", "retryInMs", "source", "stopReason",
            "tag", "taskId", "taskKind", "toolUseID"];
        string[] attachmentKeys = [.. internals, "entrypointInherited", "rendered", "renderedBesideToolResult", "renderedInHumanTurn", "renderedRole"];
        string[] metadataOnly = ["agent_listing_delta", "auto_mode", "auto_mode_rules", "command_permissions", "compact_file_reference",
            "credential_org", "critical_system_reminder", "date", "deferred_tools_delta", "deferred_tools_record",
            "diagnostics", "edited_text_file", "environment", "file", "hook_additional_context", "hook_success", "hook_system_message",
            "instructions", "invoked_skills", "mcp_instructions_delta", "model", "prompt_snapshot", "queued_command",
            "read_truncation_notice", "remote_session_change", "session_context", "session_cron_carry",
            "silent_turn_reminder", "skill_listing", "task_reminder", "task_status", "thinking_drop", "total_tokens_reminder"];
        string[] subtypes = ["api_error", "away_summary", "compact_boundary", "informational", "local_command",
            "scheduled_task_fire", "stop_hook_summary", "subagent_file_changes", "turn_duration"];
        return new([
            new("type", "custom-title", "Updates the title chosen by the user.", [.. session, "customTitle"]),
            new("type", "ai-title", "Updates the automatically generated title.", [.. session, "aiTitle"]),
            new("type", "derived-from", "Records the sessions this one continues.", [.. session, "sessions"], ["v"]),
            new("type", "pr-link", "Records the pull requests a session was linked to.",
                [.. session, "prUrl", "prRepository", "prNumber", "timestamp"]),
            new("type", "user", "Records prompts and tool results.",
                [.. entry, "origin", "isCompactSummary", "promptSource", "permissionMode", "permissionDecision",
                    "toolDenialKind", "interruptedMessageId", "interruptedByCancel", "usageLimitNote", "hostSaysNotTyped", "entrypointInherited"], userKeys),
            new("type", "assistant", "Records responses, tool calls and usage.", [.. entry, "apiError"], assistantKeys),
            new("type", "system", "Records system event metadata and subtype.", [.. entry, "subtype"], systemKeys),
            new("type", "attachment", "Records attachment metadata and type.", [.. entry, "attachment"], attachmentKeys),
            Variant.Ignore("type", "queue-operation", "Queue changes are excluded from transcript events."),
            Variant.Ignore("type", "agent-name", "Agent display names are not collected."),
            Variant.Ignore("type", "permission-mode", "Permission mode is read from prompts."),
            Variant.Ignore("type", "file-history-*", "File history is excluded from transcript events."),
            Variant.Ignore("type", "api-request*", "API request bookkeeping is excluded from transcript events."),
            Variant.Ignore("type", "data-flow-records", "Internal cross-references between responses."),
            Variant.Ignore("type", "session-owner", "Account and organization IDs of a single-account install."),
            Variant.Ignore("type", "atis-latch", "Opaque internal value."),
            Variant.Ignore("type", "last-prompt", "Copy of the last prompt."),
            Variant.Ignore("type", "call-started", "Written ahead of the tool_use event with the same ID and input."),
            Variant.Ignore("type", "mode", "Observed only as normal."),
            Variant.Ignore("type", "relocated", "Events already carry their working directory."),
            Variant.Ignore("type", "denial-counts", "Running totals; each denial is recorded with its tool result."),
            Variant.Ignore("type", "tools-used", "Derivable from tool_use events."),
            Variant.Ignore("type", "cost-state", "Dollar cost and totals; token usage is captured and cost is computed at read time."),
            Variant.Ignore("type", "continued-in", "The later session's derived-from names this one."),
            Variant.Ignore("type", "fork-context-ref", "Subagent context bookkeeping; its events carry the session and agent ID."),
            new("assistant.apiError", "usage_limit_reached", "Marks a reply cut off by the usage limit.", []),
            Variant.Ignore("assistant.apiError", "stream_idle_timeout", "Transient service error."),
            Variant.Ignore("assistant.apiError", "connection_failed", "Transient service error."),
            .. subtypes.Select(value => new Variant("system.subtype", value, "Records the subtype as event metadata.", [])),
            .. metadataOnly.Select(value => new Variant("attachment.type", value, "Records the attachment type as event metadata.", [])),
            .. new[] { "task-notification", "auto-continuation", "peer", "coordinator" }.Select(value =>
                new Variant("origin.kind", value, "Known non-human origin; the prompt is not visible.", [])),
            new("origin.kind", "human", "Identifies user-authored prompts.", ["kind"]),
            new("message.content.type", "text", "Captures visible text.", ["type", "text"], ["citations"]),
            new("message.content.type", "image", "Captures the image source.", ["type", "source"]),
            new("message.content.type", "document", "Captures the document and citation metadata.",
                ["type", "source", "title", "context", "citations"]),
            new("message.content.type", "tool_use", "Captures tool calls and their inputs.", ["type", "name", "input", "id"], ["caller"]),
            new("message.content.type", "tool_result", "Captures tool result metadata and errors.",
                ["type", "tool_use_id", "content", "is_error"]),
            Variant.Ignore("message.content.type", "thinking", "Private reasoning is stripped from dialogue."),
            Variant.Ignore("message.content.type", "redacted_thinking", "Redacted reasoning is stripped from dialogue."),
            Variant.Ignore("message.content.type", "signature", "Reasoning signatures are stripped from dialogue."),
        ], [
            new("user.message", ["content"], ["role"]),
            new("user.permissionDecision", ["decision", "source"], ["circuitBreaker", "grantScope", "reasonCode", "reasonType", "ruleSource"]),
            new("assistant.message", ["id", "model", "content", "usage"], ["container", "context_management", "diagnostics",
                "input_transformations", "role", "stop_details", "stop_reason", "stop_sequence", "type"]),
            new("assistant.message.usage", ["input_tokens", "output_tokens", "cache_read_input_tokens",
                "cache_creation_input_tokens", "output_tokens_details"], ["cache_creation", "fallback_credit", "inference_geo",
                "iterations", "server_tool_use", "service_tier", "speed"]),
            new("assistant.message.usage.output_tokens_details", ["thinking_tokens"]),
        ], [new("session"), new("event", "row_type"), new("usage")]);
    }
}
