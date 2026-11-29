CREATE INDEX rollout_events_by_turn ON rollout_events(thread_id, turn_id, recorded_at_utc_ms, event_id);
CREATE INDEX rollout_events_by_activity_time ON rollout_events(COALESCE(completed_at_utc_ms,recorded_at_utc_ms,started_at_utc_ms));
