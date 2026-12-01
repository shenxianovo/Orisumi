CREATE TABLE capability_access_observations (
    run_id INTEGER NOT NULL REFERENCES capture_runs(run_id),
    run_sequence INTEGER NOT NULL,
    observed_at_utc_ms INTEGER NOT NULL,
    entry_id TEXT NOT NULL REFERENCES capability_access_entries(entry_id),
    event_kind TEXT NOT NULL CHECK (event_kind IN ('snapshot', 'appeared', 'changed', 'removed')),
    started_at_filetime INTEGER,
    is_in_use INTEGER CHECK (is_in_use IN (0, 1)),
    stopped_at_filetime INTEGER,
    CHECK (is_in_use <> 1 OR stopped_at_filetime IS NULL),
    CHECK (is_in_use <> 0 OR stopped_at_filetime IS NOT NULL),
    CHECK (event_kind <> 'removed' OR (started_at_filetime IS NULL AND is_in_use IS NULL AND stopped_at_filetime IS NULL)),
    PRIMARY KEY (run_id, run_sequence)
);
