using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class XSchema
{
    public static StreamSchema Schema { get; } = new("facts", "x", [
        new("tweet", KindShape.State, 1, false, "mixed", "<post_id>",
            "Content of related posts and their direct references, shared across viewers.",
            "Invisible posts do not erase earlier observations. Truncated text cannot replace complete text.", [
            new("post_id", "TEXT", "X post ID."),
            new("created_at", "INTEGER", "Publication or repost time reported by X.", Unit: "utc_ms"),
            new("author_id", "TEXT", "Author user ID."),
            new("text", "TEXT", "Note text or legacy full text.", EmptyMeaning: "empty body"),
            new("text_complete", "INTEGER", "Whether text was complete (0/1)."),
            new("lang", "TEXT", "Language reported by X."),
            new("conversation_id", "TEXT", "Conversation root post ID."),
            new("in_reply_to_id", "TEXT", "Parent post ID."),
            new("quoted_id", "TEXT", "Quoted post ID."),
            new("retweet_of_id", "TEXT", "Original post ID for a viewer's repost."),
            new("urls_json", "TEXT", "JSON array of expanded HTTPS links."),
            new("media_json", "TEXT", "JSON array of media type, HTTPS URL and optional alternative text."),
            new("card_json", "TEXT", "Selected link preview fields as JSON."),
            new("article_title", "TEXT", "Linked X article title."),
            new("edit_ids", "TEXT", "JSON array of post IDs in edit order.")]),
        new("user", KindShape.State, 1, false, "mixed", "<user_id>",
            "Viewer, author or followed user.", "Names and handles can change.", [
            new("user_id", "TEXT", "X user ID."), new("handle", "TEXT", "Handle without @."),
            new("name", "TEXT", "Display name.")]),
        new("engagement", KindShape.State, 1, true, "mixed", "<account>/<post_id>",
            "Viewer's observed relationship with a post.", "Each flag is independent. Absence from lists never clears a flag.", [
            new("account", "TEXT", "Viewer user ID."), new("post_id", "TEXT", "X post ID."),
            new("liked", "INTEGER", "Liked (0/1)."), new("bookmarked", "INTEGER", "Bookmarked (0/1)."),
            new("reposted", "INTEGER", "Reposted (0/1).")]),
        new("folder", KindShape.State, 1, true, "mixed", "<account>/<folder_id>",
            "Bookmark folder.", "An acknowledged deletion writes gone.", [
            new("account", "TEXT", "Viewer user ID."), new("folder_id", "TEXT", "Bookmark collection ID."),
            new("name", "TEXT", "Folder name.")]),
        new("folder_item", KindShape.State, 1, true, "mixed", "<account>/<folder_id>/<post_id>",
            "Bookmark folder membership.", "Only explicit removals establish absence.", [
            new("account", "TEXT", "Viewer user ID."), new("folder_id", "TEXT", "Bookmark collection ID."),
            new("post_id", "TEXT", "X post ID."), new("present", "INTEGER", "Membership (0/1).")]),
        new("action", KindShape.Event, 1, false, "notify", "",
            "Operation acknowledged by X in this browser.", "at is when the acknowledgement was observed.", [
            new("account", "TEXT", "Viewer user ID.", NotNull: true),
            new("action", "TEXT", "like/unlike, bookmark/unbookmark, repost/unrepost, post/reply/quote/delete, follow/unfollow or folder_add/remove/create/rename/delete.", NotNull: true),
            new("post_id", "TEXT", "Target or newly published post ID."), new("user_id", "TEXT", "Follow target ID."),
            new("folder_id", "TEXT", "Bookmark collection ID.")]),
        new("list_read", KindShape.Event, 1, false, "mixed", "",
            "One page of a viewer list.", "Response order is preserved. A missing post does not prove removal.", [
            new("account", "TEXT", "Viewer user ID.", NotNull: true),
            new("list", "TEXT", "likes, bookmarks, folder or posts.", NotNull: true),
            new("folder_id", "TEXT", "Bookmark collection ID."),
            new("first_page", "INTEGER", "Request without a cursor (0/1).", NotNull: true),
            new("post_ids", "TEXT", "Ordered JSON array of post IDs.", NotNull: true),
            new("sync_id", "TEXT", "Active refresh ID when read in the refresh tab.")]),
        new("sync", KindShape.Event, 1, false, "mixed", "",
            "One background list refresh.", "Match visits by run profile, URL and inclusive time range. A skipped refresh has no tab.", [
            new("sync_id", "TEXT", "Refresh UUID.", NotNull: true),
            new("trigger", "TEXT", "alarm or manual.", NotNull: true),
            new("browser_session", "TEXT", "Chrome session ID.", NotNull: true),
            new("tab_id", "INTEGER", "Background Chrome tab ID."),
            new("started_at", "INTEGER", "Refresh start.", Unit: "utc_ms", NotNull: true),
            new("ended_at", "INTEGER", "Refresh end.", Unit: "utc_ms", NotNull: true),
            new("urls_json", "TEXT", "JSON array of navigated HTTPS URLs.", NotNull: true),
            new("result", "TEXT", "anchor_reached, anchor_missing, empty, failed, skipped_no_account or skipped_no_window.", NotNull: true)]),
    ]);
}
