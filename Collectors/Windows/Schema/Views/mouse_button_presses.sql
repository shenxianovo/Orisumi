CREATE VIEW mouse_button_presses AS
-- One row per press: a button_down paired with the same button's next event in the run. The press is released only
-- when that next event is a button_up and the input channel did not go unavailable in between; otherwise the release
-- is unknown (NULL). A button_up without a preceding button_down is not a press.
WITH ordered AS (
    SELECT *,
        LEAD(event_kind) OVER w AS next_kind, LEAD(run_sequence) OVER w AS next_sequence,
        LEAD(observed_at_utc_ms) OVER w AS next_at, LEAD(x_pixels) OVER w AS next_x, LEAD(y_pixels) OVER w AS next_y
    FROM mouse_button_events
    WINDOW w AS (PARTITION BY run_id, button ORDER BY run_sequence)
), presses AS (
    SELECT o.*, o.next_kind = 'button_up' AND NOT EXISTS (
        SELECT 1 FROM capture_channel_events c WHERE c.run_id = o.run_id AND c.channel = 'input' AND c.available = 0
            AND c.run_sequence > o.run_sequence AND c.run_sequence < o.next_sequence) AS released
    FROM ordered o WHERE o.event_kind = 'button_down'
)
SELECT run_id, run_sequence, button,
    observed_at_utc_ms AS pressed_at_utc_ms, x_pixels AS pressed_x_pixels, y_pixels AS pressed_y_pixels,
    CASE WHEN released THEN next_at END AS released_at_utc_ms,
    CASE WHEN released THEN next_x END AS released_x_pixels,
    CASE WHEN released THEN next_y END AS released_y_pixels
FROM presses;
