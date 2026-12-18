using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class BilibiliSchema
{
    private static readonly FieldSpec Account = new("account", "TEXT", "Viewer mid.");
    private static readonly FieldSpec MediaKey = new("media_key", "TEXT", "av:<aid>, ep:<epid>, pgc:<season_id>, cv:<cvid> or fav<type>:<id>.");
    private static readonly FieldSpec Target = new("target", "TEXT", "mid:<mid> or pgc:<season_id>.");
    private static readonly FieldSpec FolderId = new("folder_id", "TEXT", "Favorite folder ID.");
    private static readonly FieldSpec Cid = new("cid", "TEXT", "Video part ID.");
    private static readonly FieldSpec Page = new("page", "INTEGER", "One-based part number.");
    private static readonly FieldSpec Oid = new("oid", "TEXT", "Source object ID.");
    private static readonly FieldSpec OidType = new("oid_type", "INTEGER", "Source object type code.");
    private static readonly FieldSpec RootId = new("root_id", "TEXT", "Thread root reply ID.", EmptyMeaning: "no ancestor");

    public static StreamSchema Schema { get; } = new("facts", "bilibili", [
        new("media", KindShape.State, 1, false, "mixed", "<media_key>",
            "Media related to a viewer.", "List metadata may be partial.", [
            MediaKey, new("bvid", "TEXT", "Video BV identifier."), new("season_id", "TEXT", "Series identifier."),
            new("title", "TEXT", "Media title."), new("description", "TEXT", "Media description.", EmptyMeaning: "empty description"),
            new("author_id", "TEXT", "Uploader mid."), new("category", "TEXT", "Category name."),
            new("tags_json", "TEXT", "JSON array of tag names."), new("duration_ms", "INTEGER", "Total duration.", Unit: "ms"),
            new("published_at", "INTEGER", "Publication time.", Unit: "utc_ms"), new("part_count", "INTEGER", "Number of parts.")]),
        new("part", KindShape.State, 1, false, "mixed", "<cid>",
            "Individual video part.", "Part metadata may arrive after playback.", [
            Cid, MediaKey, Page, new("title", "TEXT", "Part title."), new("duration_ms", "INTEGER", "Part duration.", Unit: "ms")]),
        new("user", KindShape.State, 1, false, "mixed", "<mid>",
            "Viewer, author, sender or followed user.", "Display names can change.", [
            new("mid", "TEXT", "Bilibili user ID."), new("name", "TEXT", "Display name.")]),
        new("history_item", KindShape.State, 1, false, "mixed", "<account>/<business>:<oid>",
            "Latest history entry reported for this object.", "A new viewed_at does not imply another open. Live streams are excluded.", [
            Account, new("business", "TEXT", "History business type."), MediaKey, Cid, Page,
            new("viewed_at", "INTEGER", "Most recent viewing time reported by Bilibili.", Unit: "utc_ms"),
            new("progress_ms", "INTEGER", "Reported viewing position.", Unit: "ms"),
            new("finished", "INTEGER", "Marked finished (0/1)."), new("device_type", "INTEGER", "Reported device code.")]),
        new("engagement", KindShape.State, 1, true, "mixed", "<account>/<media_key>",
            "Viewer's relationship with media.", "Fields update independently. A missing item does not clear any field.", [
            Account, MediaKey, new("liked", "INTEGER", "Liked (0/1)."), new("coins", "INTEGER", "Known coin count."),
            new("coined_at", "INTEGER", "Coin time reported by the recent coins list.", Unit: "utc_ms"),
            new("favorited", "INTEGER", "In at least one favorite folder (0/1).")]),
        new("folder", KindShape.State, 1, true, "mixed", "<account>/<folder_id>",
            "Viewer's favorite folder.", "Absence from a list does not establish deletion.", [
            Account, FolderId, new("name", "TEXT", "Folder name."), new("private", "INTEGER", "Private (0/1).")]),
        new("folder_item", KindShape.State, 1, true, "mixed", "<account>/<folder_id>/<media_key>",
            "Favorite folder membership.", "Only explicit removals establish absence.", [
            Account, FolderId, MediaKey, new("present", "INTEGER", "Member (0/1)."),
            new("favorited_at", "INTEGER", "Time added, as reported by the list.", Unit: "utc_ms")], HasCleared: true),
        new("follow", KindShape.State, 1, true, "mixed", "<account>/<target>",
            "Viewer's subscription to an uploader or series.", "Lists establish only positive membership.", [
            Account, Target, new("following", "INTEGER", "Following (0/1)."),
            new("followed_at", "INTEGER", "Subscription time reported by the list. Bilibili reports none for series.", Unit: "utc_ms")], HasCleared: true),
        new("comment", KindShape.State, 1, false, "mixed", "<rpid>",
            "Viewer's comment or the direct parent of a viewer's reply.", "A confirmed deletion writes gone, including across segments.", [
            new("rpid", "TEXT", "Exact reply ID."), Oid, OidType, MediaKey, RootId,
            new("parent_id", "TEXT", "Parent reply ID.", EmptyMeaning: "no parent"), new("author_id", "TEXT", "Author mid."),
            new("text", "TEXT", "Comment text."), new("created_at", "INTEGER", "Comment time.", Unit: "utc_ms")]),
        new("inbox_message", KindShape.State, 1, false, "mixed", "<account>/<kind>/<id>",
            "Message center reply or mention.", "Only messages loaded by the viewer are observed.", [
            Account, new("kind", "TEXT", "reply or at."), new("message_id", "TEXT", "Message ID."),
            new("sender_id", "TEXT", "Sender mid."), new("happened_at", "INTEGER", "Message time.", Unit: "utc_ms"),
            Oid, OidType, MediaKey, new("source_id", "TEXT", "Source item ID."), new("target_id", "TEXT", "Target item ID."), RootId,
            new("source_text", "TEXT", "Text of the reply or mention."), new("target_text", "TEXT", "Text of the comment replied to."), new("title", "TEXT", "Related title.")]),
        new("playback", KindShape.Event, 1, false, "notify", "",
            "Uninterrupted playback under fixed settings.",
            "Identity fields can be unknown. Progress is saved every 15 seconds during normal playback. After interruption, only the last successful save is confirmed.", [
            Account with { NotNull = true }, MediaKey, Cid, Page, new("play_id", "TEXT", "Playback instance UUID.", NotNull: true),
            new("browser_session", "TEXT", "Original Chrome session ID.", NotNull: true),
            new("tab_id", "INTEGER", "Chrome tab ID.", NotNull: true),
            new("started_at", "INTEGER", "Interval start.", Unit: "utc_ms", NotNull: true),
            new("ended_at", "INTEGER", "Interval end or last saved observation.", Unit: "utc_ms", NotNull: true),
            new("from_ms", "INTEGER", "Initial playback position.", Unit: "ms", NotNull: true),
            new("to_ms", "INTEGER", "Last continuous position before any jump.", Unit: "ms", NotNull: true),
            new("rate", "REAL", "Playback speed multiplier.", NotNull: true),
            new("muted", "INTEGER", "Player muted (0/1).", NotNull: true),
            new("visible", "INTEGER", "Document visible (0/1).", NotNull: true),
            new("end", "TEXT", "pause, seek, rate, muted, visibility, source, ended, leave or lost.", NotNull: true)]),
        new("action", KindShape.Event, 1, false, "notify", "",
            "Operation acknowledged by Bilibili in this browser.", "One row per folder change. A triple has one row.", [
            Account with { NotNull = true },
            new("action", "TEXT", "like/unlike, coin, triple, favorite/unfavorite, follow/unfollow, follow_season/unfollow_season, comment/reply/comment_delete.", NotNull: true),
            MediaKey, Target, FolderId, new("comment_id", "TEXT", "Comment ID."), new("coins", "INTEGER", "Coins spent in this operation.")]),
        new("list_read", KindShape.Event, 1, false, "mixed", "",
            "One page of a viewer list.", "Response order is preserved. Absence does not prove removal.", [
            Account with { NotNull = true }, new("list", "TEXT", "history, folders, folder, likes, coins, seasons, followings, reply or at.", NotNull: true),
            FolderId, new("first_page", "INTEGER", "First page (0/1).", NotNull: true),
            new("keys_json", "TEXT", "Ordered JSON array of history business:oid, folder IDs, media keys, follow targets or message IDs.", NotNull: true),
            new("sync_id", "TEXT", "Refresh UUID for observations from the background tab.")]),
        SiteSchema.Sync(riskBlocked: true),
    ]);
}
