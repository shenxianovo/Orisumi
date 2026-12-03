CREATE VIEW capture_coverage AS
 SELECT 'sync' AS scope, 'snapshot' AS mode, started_at_utc_ms, stopped_at_utc_ms,
 COALESCE(stop_reason,'unconfirmed') AS evidence, error AS detail, run_id, confirmed_until_utc_ms
 FROM capture_runs
 UNION ALL
 SELECT scope, 'snapshot', observed_at_utc_ms, observed_at_utc_ms, 'read_failed', error, run_id, NULL
 FROM capture_read_failures;
