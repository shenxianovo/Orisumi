CREATE TABLE audio_session_presence_events (
    run_id INTEGER NOT NULL REFERENCES capture_runs(run_id),
    run_sequence INTEGER NOT NULL,
    observed_at_utc_ms INTEGER NOT NULL,
    audio_session_id TEXT NOT NULL REFERENCES audio_sessions(audio_session_id),
    event_kind TEXT NOT NULL CHECK (event_kind IN ('snapshot', 'appeared', 'disappeared')),
    PRIMARY KEY (run_id, run_sequence)
);
