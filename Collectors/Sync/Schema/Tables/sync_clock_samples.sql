CREATE TABLE sync_clock_samples (
    session_id INTEGER NOT NULL REFERENCES sync_sessions(session_id),
    sample_index INTEGER NOT NULL,
    local_sent_at_utc_us INTEGER NOT NULL,
    peer_received_at_utc_us INTEGER NOT NULL,
    peer_sent_at_utc_us INTEGER NOT NULL,
    local_received_at_utc_us INTEGER NOT NULL,
    PRIMARY KEY(session_id,sample_index)
);
