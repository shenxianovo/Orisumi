CREATE INDEX transcript_events_by_parent ON transcript_events(session_id,parent_uuid);
CREATE INDEX transcript_events_by_tool_use ON transcript_events(session_id,tool_use_id) WHERE tool_use_id IS NOT NULL;
CREATE INDEX transcript_events_by_time ON transcript_events(created_at_utc_ms);
CREATE INDEX transcript_messages_by_session_time ON transcript_events(session_id,created_at_utc_ms)
    WHERE block_type IN ('text','image','document') AND row_type IN ('user','assistant');
