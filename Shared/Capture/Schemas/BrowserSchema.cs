using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class BrowserSchema
{
    public static StreamSchema Schema { get; } = new("facts", "browser", [
        new("browser", KindShape.State, 1, true, "mixed", "<profile_id>/<browser_session>",
            "Chrome session and focused window.", "Focus is scoped to the profile.", [
                new("browser", "TEXT", "Browser product."), new("profile_id", "TEXT", "Extension profile ID."),
                new("browser_session", "TEXT", "Browser session ID."),
                new("focused_window", "TEXT", "Focused window key.", Channel: "tabs", EmptyMeaning: "no Chrome window focused")]),
        new("window", KindShape.State, 1, true, "mixed", "<profile_id>/<browser_session>/w/<window_id>",
            "Chrome window and its active tab.", "Window IDs are session-local.", [
                new("browser_key", "TEXT", "Owning browser key."), new("window_id", "INTEGER", "Chrome window ID."),
                new("active_tab", "TEXT", "Active tab key.", Channel: "tabs", EmptyMeaning: "no active tab")]),
        new("tab", KindShape.State, 1, true, "mixed", "<profile_id>/<browser_session>/t/<tab_id>",
            "Tab location and page metadata.", "Tab IDs are session-local.", [
                new("window", "TEXT", "Owning window key.", Channel: "tabs", EmptyMeaning: "detached/dragging"),
                new("url", "TEXT", "Tab URL.", Channel: "tabs", EmptyMeaning: "empty url"),
                new("title", "TEXT", "Tab title.", Channel: "tabs", EmptyMeaning: "empty title")]),
        new("download", KindShape.State, 1, true, "mixed", "chrome/<profile_id>/<download_id>",
            "Download record and transfer state.", "Snapshots see records retained by Chrome.", [
                new("url", "TEXT", "Requested URL."), new("started_at", "INTEGER", "Download start.", Unit: "utc_ms"),
                new("final_url", "TEXT", "Final URL after redirects."),
                new("total_bytes", "INTEGER", "Reported download size.", Unit: "bytes"), new("mime_type", "TEXT", "Response MIME type."),
                new("state", "TEXT", "in_progress, complete or interrupted."),
                new("ended_at", "INTEGER", "Download end.", Unit: "utc_ms"), new("local_path", "TEXT", "Local filename.")], HasCleared: true),
        new("bookmark", KindShape.State, 1, true, "mixed", "chrome/<profile_id>/<bookmark_id>",
            "Bookmark tree node.", "Last use is sampled from snapshots.", [
                new("node_kind", "TEXT", "root, folder or bookmark."), new("added_at", "INTEGER", "Node creation time.", Unit: "utc_ms"),
                new("parent", "TEXT", "Parent bookmark key.", EmptyMeaning: "root"), new("title", "TEXT", "Node title.", EmptyMeaning: "empty title"),
                new("url", "TEXT", "Bookmarked URL.", EmptyMeaning: "no url"), new("last_used_at", "INTEGER", "Last use.", Unit: "utc_ms")]),
        new("page", KindShape.State, 1, false, "replay", "chrome/<profile_id>/<url>", "History page title.", "Title reflects the history read time.", [
            new("browser", "TEXT", "Browser product."), new("profile_id", "TEXT", "Extension profile ID."), new("url", "TEXT", "History URL."),
            new("title", "TEXT", "Page title.", EmptyMeaning: "empty title")]),
        new("visit", KindShape.Event, 1, false, "replay", "", "Retained browser history visit.", "History may be removed before replay.", [
            new("browser", "TEXT", "Browser product.", NotNull: true), new("profile_id", "TEXT", "Extension profile ID.", NotNull: true),
            new("visit_id", "TEXT", "Chrome visit identifier.", NotNull: true), new("visited_at", "INTEGER", "Visit time.", Unit: "utc_ms", NotNull: true),
            new("url", "TEXT", "Visited URL.", NotNull: true), new("transition", "TEXT", "Navigation transition."),
            new("referring_visit_id", "TEXT", "Referring visit ID.", EmptyMeaning: "none"), new("is_local", "INTEGER", "Local visit (0/1).")], MinimalEnvelope: true),
        new("rejected_delivery", KindShape.Event, 1, false, "mixed", "", "Permanently rejected extension delivery.", "Only identifiable deliveries can be acknowledged.", [
            new("profile_id", "TEXT", "Extension profile ID.", NotNull: true), new("queue_id", "TEXT", "Outbox ID.", NotNull: true),
            new("sequence", "INTEGER", "Outbox sequence.", NotNull: true), new("scope", "TEXT", "Delivery scope.", NotNull: true),
            new("payload_json", "TEXT", "Original delivery.", NotNull: true), new("error", "TEXT", "Rejection reason.", NotNull: true)], MinimalEnvelope: true)
    ]);
}
