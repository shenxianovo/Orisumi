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
            new("client", "TEXT", "Posting client named by X, kept only for the viewer's own posts."),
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
        new("inbox_message", KindShape.State, 1, false, "mixed", "<account>/<post_id>",
            "Post by someone else that replies to, quotes or mentions the viewer.",
            "Only notifications loaded by the viewer are observed. The post itself is in tweet.", [
            new("account", "TEXT", "Viewer user ID."),
            new("kind", "TEXT", "reply (to the viewer's post), quote (of one) or mention."),
            new("post_id", "TEXT", "X post ID.")]),
        new("action", KindShape.Event, 1, false, "notify", "",
            "Operation acknowledged by X in this browser.", "at is when the acknowledgement was observed.", [
            new("account", "TEXT", "Viewer user ID.", NotNull: true),
            new("action", "TEXT", "like/unlike, bookmark/unbookmark, repost/unrepost, post/reply/quote/delete, follow/unfollow or folder_add/remove/create/rename/delete.", NotNull: true),
            new("post_id", "TEXT", "Target or newly published post ID."), new("user_id", "TEXT", "Follow target ID."),
            new("folder_id", "TEXT", "Bookmark collection ID.")]),
        new("list_read", KindShape.Event, 1, false, "mixed", "",
            "One page of a viewer list.", "Response order is preserved, without the pinned post. A missing post does not prove removal.", [
            new("account", "TEXT", "Viewer user ID.", NotNull: true),
            new("list", "TEXT", "likes, bookmarks, folder, posts (the viewer's posts and replies) or reposts.", NotNull: true),
            new("folder_id", "TEXT", "Bookmark collection ID."),
            new("first_page", "INTEGER", "Request without a cursor (0/1).", NotNull: true),
            new("post_ids", "TEXT", "Ordered JSON array of post IDs.", NotNull: true),
            new("sync_id", "TEXT", "Active refresh ID when read in the refresh tab.")]),
        SiteSchema.Sync(riskBlocked: false),
    ]);
}
