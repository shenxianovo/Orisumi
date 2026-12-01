CREATE TABLE audio_output_observations (
    run_id INTEGER NOT NULL REFERENCES capture_runs(run_id),
    run_sequence INTEGER NOT NULL,
    observed_at_utc_ms INTEGER NOT NULL,
    audio_session_id TEXT NOT NULL REFERENCES audio_sessions(audio_session_id),
    is_running INTEGER CHECK (is_running IN (0, 1)),
    PRIMARY KEY (run_id, run_sequence)
);
