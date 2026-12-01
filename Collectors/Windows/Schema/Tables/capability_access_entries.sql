CREATE TABLE capability_access_entries (
    entry_id TEXT PRIMARY KEY NOT NULL,
    capability TEXT NOT NULL CHECK (capability IN ('webcam', 'microphone')),
    is_packaged INTEGER NOT NULL CHECK (is_packaged IN (0, 1)),
    entry_key TEXT NOT NULL,
    UNIQUE (capability, is_packaged, entry_key)
);
