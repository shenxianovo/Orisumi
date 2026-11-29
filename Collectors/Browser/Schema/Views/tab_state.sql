CREATE VIEW tab_state AS
SELECT t.*,
       (SELECT is_present FROM tab_presence_events WHERE tab_key=t.tab_key ORDER BY observation_id DESC LIMIT 1) AS is_present,
       w.window_key, w.has_window,
       (SELECT url FROM tab_url_observations WHERE tab_key=t.tab_key ORDER BY observation_id DESC LIMIT 1) AS url,
       (SELECT title FROM tab_title_observations WHERE tab_key=t.tab_key ORDER BY observation_id DESC LIMIT 1) AS title
FROM tabs t LEFT JOIN tab_window_observations w ON w.tab_key=t.tab_key AND w.observation_id=(
    SELECT MAX(observation_id) FROM tab_window_observations WHERE tab_key=t.tab_key);
