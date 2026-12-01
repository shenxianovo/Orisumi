CREATE TABLE audio_sessions (
    audio_session_id TEXT PRIMARY KEY NOT NULL,
    run_id INTEGER NOT NULL REFERENCES capture_runs(run_id),
    direction TEXT NOT NULL CHECK (direction IN ('input', 'output')),
    endpoint_id TEXT NOT NULL,
    endpoint_name TEXT,
    session_identifier TEXT,
    session_instance_identifier TEXT,
    pid INTEGER,
    created_at_filetime INTEGER,
    executable_path TEXT,
    aumid TEXT,
    app_name TEXT,
    is_elevated INTEGER CHECK (is_elevated IN (0, 1)),
    process_instance_id TEXT REFERENCES process_instances(process_instance_id)
);
