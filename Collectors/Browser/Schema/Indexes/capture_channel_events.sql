CREATE INDEX tab_gaps_by_run ON capture_channel_events(run_id,started_at_utc_ms,stopped_at_utc_ms)
    WHERE scope='tabs' AND evidence IN ('snapshot_timeout','reconciliation_changed');
