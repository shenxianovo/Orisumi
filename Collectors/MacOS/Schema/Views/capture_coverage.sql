CREATE VIEW capture_coverage AS
SELECT 'foreground' AS scope, 'notification' AS mode, started_at_utc_ms, stopped_at_utc_ms,
    COALESCE(stop_reason,'unconfirmed') AS evidence, error AS detail, run_id, confirmed_until_utc_ms
FROM capture_runs
UNION ALL
SELECT c.channel, CASE WHEN c.channel IN ('windows','window_title','microphone','audio_output','camera') THEN 'snapshot' ELSE 'notification' END,
    c.observed_at_utc_ms, COALESCE(next.observed_at_utc_ms,r.stopped_at_utc_ms),
    CASE WHEN c.available=1 THEN 'available' ELSE 'unavailable' END, c.reason, c.run_id, NULL
FROM capture_channel_events c JOIN capture_runs r USING(run_id)
LEFT JOIN capture_channel_events next ON next.run_id=c.run_id AND next.run_sequence=(
    SELECT n.run_sequence FROM capture_channel_events n
    WHERE n.run_id=c.run_id AND n.channel=c.channel AND n.run_sequence>c.run_sequence
    ORDER BY n.run_sequence LIMIT 1)
UNION ALL
SELECT m.channel,m.mode,m.observed_at_utc_ms,COALESCE(next.observed_at_utc_ms,r.stopped_at_utc_ms),'method_selected',NULL,m.run_id,NULL
FROM capture_method_events m JOIN capture_runs r USING(run_id)
LEFT JOIN capture_method_events next ON next.run_id=m.run_id AND next.run_sequence=(
    SELECT n.run_sequence FROM capture_method_events n
    WHERE n.run_id=m.run_id AND n.channel=m.channel AND n.run_sequence>m.run_sequence
    ORDER BY n.run_sequence LIMIT 1)
UNION ALL
-- Failures from before the scope column carry it in the error text instead.
SELECT COALESCE(scope,'foreground'),'notification',observed_at_utc_ms,observed_at_utc_ms,'read_failed',error,run_id,NULL
FROM capture_read_failures;
