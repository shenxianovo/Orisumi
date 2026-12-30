using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class XSchema
{
    public static IReadOnlyList<string> SyncResults { get; } = SiteSchema.CommonSyncResults;

    public static StreamSchema Schema { get; } = new("facts", "x", [
        new("tweet", ObservationKind.Sampled, IdentityScope.Global, false, "mixed", "<post_id>",
            "相关帖子和直接引用的内容，多个账号共用",
            "帖子不可见时保留旧记录，截断的文本不覆盖完整文本", [
            new("post_id", "TEXT", "X 帖子 ID"),
            new("created_at", "INTEGER", "X 报告的发布或转发时间", Unit: "utc_ms"),
            new("author_id", "TEXT", "作者的用户 ID"),
            new("text", "TEXT", "长文正文或旧版全文", EmptyMeaning: "正文为空"),
            new("text_complete", "INTEGER", "文本是否完整（0/1）"),
            new("lang", "TEXT", "X 报告的语言"),
            new("conversation_id", "TEXT", "对话根帖 ID"),
            new("in_reply_to_id", "TEXT", "父帖 ID"),
            new("in_reply_to_user_id", "TEXT", "回复对象的用户 ID，父帖不可见时也可能有值"),
            new("mentions_json", "TEXT", "正文提及的账号，hidden 为 true 表示在回复头里自动带上"),
            new("quoted_id", "TEXT", "引用的帖子 ID"),
            new("retweet_of_id", "TEXT", "当前账号转发的原帖 ID"),
            new("urls_json", "TEXT", "展开后的 HTTP 或 HTTPS 链接组成的 JSON 数组"),
            new("media_json", "TEXT", "媒体列表，含类型、预览图、替代文本和可见的视频版本、时长等"),
            new("media_keys_json", "TEXT", "导出记录中的附件键列表"),
            new("card_json", "TEXT", "链接预览中选取的字段，存为 JSON"),
            new("article_title", "TEXT", "关联的 X 文章标题"),
            new("article_text", "TEXT", "关联的 X 文章正文"),
            new("client", "TEXT", "X 标注的发布客户端，只保留当前账号自己发布的帖子的客户端"),
            new("edit_ids", "TEXT", "按编辑顺序排列的帖子 ID 数组（JSON）")]),
        new("user", ObservationKind.Sampled, IdentityScope.Global, false, "mixed", "<user_id>",
            "当前账号、作者或关注的用户", "名称和用户名均可能更改", [
            SiteSchema.RequestedAt,
            new("user_id", "TEXT", "X 用户 ID"), new("handle", "TEXT", "去掉 @ 的用户名"),
            new("name", "TEXT", "显示名"), new("avatar_url", "TEXT", "头像链接"),
            new("bio", "TEXT", "用户简介", EmptyMeaning: "没有简介"),
            .. ProfileCounts()]),
        new("account_metrics", ObservationKind.Sampled, IdentityScope.Account, true, "snapshot", "<account>",
            "本人账号统计", "各列表与统计读取时间可能不同", [
            SiteSchema.RequestedAt,
            new("account", "TEXT", "当前账号的用户 ID"), .. ProfileCounts(), ReadAt()]),
        new("post_metrics", ObservationKind.Sampled, IdentityScope.Global, true, "snapshot", "<post_id>",
            "本人帖子的互动与展示数", "计数可能包含不可见的用户，缺失的字段不能作零处理", [
            SiteSchema.RequestedAt,
            new("post_id", "TEXT", "本人帖子 ID"), new("account", "TEXT", "帖子作者 ID"),
            new("like_count", "INTEGER", "点赞数"), new("reply_count", "INTEGER", "回复数"),
            new("quote_count", "INTEGER", "引用数"), new("repost_count", "INTEGER", "转帖数"),
            new("bookmark_count", "INTEGER", "书签数"), new("impression_count", "INTEGER", "展示数"),
            new("non_public_json", "TEXT", "导出时本人可见的非公开统计"),
            new("organic_json", "TEXT", "导出时可见的自然流量统计"), ReadAt()]),
        new("post_reaction", ObservationKind.Sampled, IdentityScope.Account, false, "snapshot", "<account>/<post_id>/<kind>/<user_id>",
            "本人帖子上可见的赞和转帖", "名单可能不全，未出现不能证明取消。操作时刻未知", [
            new("account", "TEXT", "帖子作者 ID"), new("post_id", "TEXT", "本人帖子 ID"),
            new("kind", "TEXT", "like 为赞，repost 为转帖"), new("user_id", "TEXT", "操作人 ID"), ReadAt()]),
        new("follow", ObservationKind.Sampled, IdentityScope.Account, true, "mixed", "<follower_id>/<followed_id>",
            "本人关注和被关注的关系", "按明确关系标志、名单和本机确认的操作更新，名单缺项不表示取关", [
            new("account", "TEXT", "观测到该关系的登录账号，可能是任一端"),
            new("follower_id", "TEXT", "关注方 ID"), new("followed_id", "TEXT", "被关注方 ID"),
            new("present", "INTEGER", "是否关注（0/1），历史导出名单只含已关注的关系"),
            SiteSchema.RequestedAt, ReadAt()]),
        new("people_read", ObservationKind.Event, IdentityScope.Account, false, "mixed", "",
            "本人的一页互动名单", "只记录网页实际列出的账号，末页不表示所有账号都可见", [
            new("account", "TEXT", "当前账号 ID", NotNull: true),
            new("list", "TEXT", "likers、retweeters、followers、verified_followers 或 following", NotNull: true),
            SiteSchema.RequestedAt,
            new("post_id", "TEXT", "赞和转帖对应的帖子 ID"),
            new("first_page", "INTEGER", "是否为首页（0/1）", NotNull: true),
            new("last_page", "INTEGER", "网页明确到达末页（1）"),
            new("user_ids", "TEXT", "本页的用户 ID 列表", NotNull: true),
            new("sync_id", "TEXT", "后台补读 ID")]),
        new("engagement", ObservationKind.Sampled, IdentityScope.Account, true, "mixed", "<account>/<post_id>",
            "当前账号与帖子的关系", "各标记独立更新，列表缺项时保留原值", [
            new("account", "TEXT", "当前账号的用户 ID"), new("post_id", "TEXT", "X 帖子 ID"),
            SiteSchema.RequestedAt,
            new("liked", "INTEGER", "是否点赞（0/1）"), new("bookmarked", "INTEGER", "是否加入书签（0/1）"),
            new("reposted", "INTEGER", "是否转发（0/1）")]),
        new("folder", ObservationKind.Sampled, IdentityScope.Account, true, "mixed", "<account>/<folder_id>",
            "书签文件夹", "删除操作得到确认时写入 gone", [
            SiteSchema.RequestedAt,
            new("account", "TEXT", "当前账号的用户 ID"), new("folder_id", "TEXT", "书签集合 ID"),
            new("name", "TEXT", "收藏夹名称")]),
        new("folder_item", ObservationKind.Sampled, IdentityScope.Account, true, "mixed", "<account>/<folder_id>/<post_id>",
            "帖子与书签文件夹的归属关系", "只在明确移除时确认不再属于该收藏夹", [
            SiteSchema.RequestedAt,
            new("account", "TEXT", "当前账号的用户 ID"), new("folder_id", "TEXT", "书签集合 ID"),
            new("post_id", "TEXT", "X 帖子 ID"), new("present", "INTEGER", "是否属于该文件夹（0/1）")]),
        new("inbox_message", ObservationKind.Sampled, IdentityScope.Account, false, "mixed", "<account>/<post_id>",
            "他人回复、引用或提及当前账号的帖子",
            "按已加载的帖子判断，帖子内容见 tweet", [
            new("account", "TEXT", "当前账号的用户 ID"),
            new("kind", "TEXT", "互动类型，reply 为回复当前账号的帖子，quote 为引用该帖，mention 为提及"),
            new("post_id", "TEXT", "X 帖子 ID")]),
        new("action", ObservationKind.Event, IdentityScope.Account, false, "notify", "",
            "本浏览器中经 X 确认的操作", "at 是观测到确认响应的时间", [
            new("account", "TEXT", "当前账号的用户 ID", NotNull: true),
            new("action", "TEXT", "操作类型，含 like/unlike、bookmark/unbookmark、repost/unrepost、post/reply/quote/delete、follow/unfollow 或 folder_add/remove/create/rename/delete", NotNull: true),
            SiteSchema.RequestedAt,
            new("post_id", "TEXT", "目标帖或新发布帖子的 ID，转发时为原帖 ID"),
            new("repost_id", "TEXT", "本次转发成功后返回的转发帖 ID"),
            new("user_id", "TEXT", "关注对象 ID"),
            new("folder_id", "TEXT", "书签集合 ID")]),
        new("list_read", ObservationKind.Event, IdentityScope.Account, false, "mixed", "",
            "当前账号列表的一页", "按响应顺序保留，排除置顶帖。缺失不能证明已移除", [
            new("account", "TEXT", "当前账号的用户 ID", NotNull: true),
            new("list", "TEXT", "列表类型，取值为 likes、bookmarks、folder、posts（本人的帖子和回复）或 reposts", NotNull: true),
            SiteSchema.RequestedAt,
            new("folder_id", "TEXT", "书签集合 ID"),
            new("first_page", "INTEGER", "请求是否未带游标（0/1）", NotNull: true),
            new("last_page", "INTEGER", "网页明确到达末页（1）"),
            new("post_ids", "TEXT", "按顺序排列的帖子 ID 数组（JSON）", NotNull: true),
            new("sync_id", "TEXT", "在刷新标签页读取时对应的刷新 ID")]),
        SiteSchema.Sync(SyncResults),
    ]);

    private static FieldSpec ReadAt() => new("read_at", "INTEGER", "导出来源的读取时间，网页直接读取时见 at", Unit: "utc_ms");
    private static FieldSpec[] ProfileCounts() => [
        new("posts", "INTEGER", "帖子数"), new("likes", "INTEGER", "点赞数"),
        new("followers", "INTEGER", "粉丝数"), new("following", "INTEGER", "关注数"),
        new("media", "INTEGER", "媒体数"), new("listed", "INTEGER", "被列入列表数")];
}
