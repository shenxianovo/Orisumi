CREATE TABLE capture_run_configuration (
    run_id INTEGER PRIMARY KEY REFERENCES capture_runs(run_id),
    afk_threshold_ms INTEGER NOT NULL CHECK (afk_threshold_ms > 0),
    capture_windows INTEGER NOT NULL CHECK (capture_windows IN (0, 1)),
    capture_input INTEGER NOT NULL CHECK (capture_input IN (0, 1)),
    capture_microphone INTEGER CHECK (capture_microphone IN (0, 1)),
    capture_audio_output INTEGER CHECK (capture_audio_output IN (0, 1)),
    capture_camera INTEGER CHECK (capture_camera IN (0, 1)),
    -- Whether the collector ran elevated, which decides if input reaches it under an elevated foreground window.
    is_elevated INTEGER CHECK (is_elevated IN (0, 1))
);
