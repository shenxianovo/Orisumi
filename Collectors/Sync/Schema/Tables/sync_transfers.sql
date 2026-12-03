CREATE TABLE sync_transfers (
    session_id INTEGER NOT NULL REFERENCES sync_sessions(session_id),
    direction TEXT NOT NULL CHECK(direction IN ('pull','push')),
    source TEXT NOT NULL,
    database_id TEXT NOT NULL,
    outcome TEXT NOT NULL CHECK(outcome IN ('created','replaced','refused','failed')),
    reason TEXT,
    size_bytes INTEGER,
    pages INTEGER NOT NULL,
    payload_bytes INTEGER NOT NULL,
    progress_run_id INTEGER,
    progress_at_utc_ms INTEGER
);
