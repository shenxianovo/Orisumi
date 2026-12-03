CREATE TABLE sync_sessions (
    session_id INTEGER PRIMARY KEY,
    run_id INTEGER NOT NULL REFERENCES capture_runs(run_id),
    role TEXT NOT NULL CHECK(role IN ('initiator','responder')),
    peer_endpoint TEXT NOT NULL,
    peer_device_key TEXT,
    peer_instance TEXT,
    peer_version TEXT,
    started_at_utc_ms INTEGER NOT NULL,
    ended_at_utc_ms INTEGER NOT NULL,
    outcome TEXT NOT NULL CHECK(outcome IN ('completed','failed','refused','busy')),
    error TEXT,
    bytes_sent INTEGER NOT NULL,
    bytes_received INTEGER NOT NULL,
    CHECK((outcome IN ('failed','refused')) = (error IS NOT NULL))
);
