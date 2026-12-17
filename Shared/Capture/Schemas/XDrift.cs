namespace Orisumi.Capture.Schemas;

public static partial class DriftSchemas
{
    private static Variant Query(string operation, string reason) => new("operation", operation, reason, ["data"]);

    public static (string Operation, string Action, string Result, string Reason)[] XActions { get; } =
    [
        ("FavoriteTweet", "like", "favorite_tweet", "Record an acknowledged like."),
        ("UnfavoriteTweet", "unlike", "unfavorite_tweet", "Record an acknowledged unlike."),
        ("CreateBookmark", "bookmark", "tweet_bookmark_put", "Record an acknowledged bookmark."),
        ("DeleteBookmark", "unbookmark", "tweet_bookmark_delete", "Record an acknowledged bookmark removal."),
        ("CreateRetweet", "repost", "create_retweet", "Record an acknowledged repost."),
        ("DeleteRetweet", "unrepost", "unretweet", "Record an acknowledged repost removal."),
        ("CreateTweet", "post", "create_tweet", "Record the viewer's new post, quote or reply."),
        ("CreateNoteTweet", "post", "notetweet_create", "Record the viewer's new long post, quote or reply."),
        ("DeleteTweet", "delete", "delete_tweet", "Record an acknowledged post deletion."),
        ("createBookmarkFolder", "folder_create", "bookmark_collection_create", "Record the new folder and its name."),
        ("EditBookmarkFolder", "folder_rename", "bookmark_collection_update", "Record the changed folder name."),
        ("DeleteBookmarkFolder", "folder_delete", "bookmark_collection_delete", "Record folder deletion."),
        ("bookmarkTweetToFolder", "folder_add", "bookmark_collection_tweet_put", "Record a post added to a folder."),
        ("RemoveTweetFromBookmarkFolder", "folder_remove", "bookmark_collection_tweet_delete", "Record a post removed from a folder."),
    ];

    public static DriftPolicy.Declared X { get; } = new([
        Query("Viewer", "Resolve the active account."),
        Query("ViewerV2", "Resolve the active account."),
        Query("Likes", "Read liked posts and their order for the viewer."),
        Query("Bookmarks", "Read bookmarked posts and their order."),
        Query("BookmarksTimeline", "Read bookmarked posts and their order."),
        Query("BookmarkFolderTimeline", "Read membership and order in a bookmark folder."),
        Query("BookmarkFoldersSlice", "Read folder names and IDs."),
        Query("Following", "Read users followed by the viewer."),
        Query("UserTweets", "Read posts and their order on the viewer's profile."),
        Query("UserTweetsAndReplies", "Read the viewer's posts and replies."),
        Query("UserReplies*", "Read the viewer's posts and replies."),
        Query("HomeTimeline", "Read engagement flags and related posts on the home timeline."),
        Query("HomeLatestTimeline", "Read engagement flags and related posts on the latest timeline."),
        Query("TweetDetail", "Read engagement flags and related posts in a thread."),
        Query("TweetResultByRestId", "Read engagement flags and content of a single post."),
        Query("UserMedia", "Read engagement flags and related posts on the media tab."),
        Query("SearchTimeline", "Read engagement flags and related posts in search results."),
        Query("ListLatestTweetsTimeline", "Read engagement flags and related posts in a list."),
        Variant.Ignore("operation", "UserByScreenName", "The account comes from Viewer and the page state; authors come with their posts."),
        Variant.Ignore("operation", "ProfileSpotlightsQuery", "Profile page decoration."),
        Variant.Ignore("operation", "UserSportsProfile", "Profile page decoration."),
        Variant.Ignore("operation", "SidebarUserRecommendations", "Recommendations X shows, not the viewer's activity."),
        Variant.Ignore("operation", "ExploreSidebar", "Trends X shows, not the viewer's activity."),
        Variant.Ignore("operation", "DataSaverMode", "Client setting."),
        Variant.Ignore("operation", "CreatorStudioTabBarItemQuery", "Navigation chrome."),
        Variant.Ignore("operation", "grokAccountJwtQuery", "Grok credentials."),
        Variant.Ignore("operation", "isEligibleForVoButtonUpsellQuery", "Subscription upsell."),
        Variant.Ignore("operation", "useFetchProductSubscriptionsQuery", "Subscription and billing state."),
        Variant.Ignore("operation", "useSubscriptionsPaymentFailureQuery", "Subscription and billing state."),
        .. XActions.Select(a => new Variant("operation", a.Operation, a.Reason, ["data", "errors"])),
        // Ignored keys: changing counts; quotes of quotes (only direct quotes are kept, quoted_id comes from legacy); UI features.
        new("__typename", "Tweet", "Project post content, relationships and engagement flags.",
            ["__typename", "rest_id", "legacy", "core", "note_tweet", "quoted_status_result", "article", "edit_control", "card"],
            ["views", "previous_counts", "nested_quoted_tweet_results", "quotedRefResult",
             "grok_analysis_button", "grok_annotations", "grok_translated_post_with_availability", "is_translatable",
             "cashtag_attachments", "content_disclosure", "unmention_data"]),
        new("__typename", "TweetWithVisibilityResults", "Unwrap the visible post.", ["__typename", "tweet"]),
    ], [], [
        new("tweet"), new("user"), new("engagement"), new("folder"), new("folder_item"),
        new("action", "action"), new("list_read", "list"), new("sync"),
    ]);
}
