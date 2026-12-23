using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class XSchema
{
    public static StreamSchema Schema { get; } = new("facts", "x", [
        new("tweet", KindShape.State, 1, false, "mixed", "<post_id>",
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
            new("quoted_id", "TEXT", "引用的帖子 ID"),
            new("retweet_of_id", "TEXT", "当前账号转发的原帖 ID"),
            new("urls_json", "TEXT", "展开后的 HTTPS 链接组成的 JSON 数组"),
            new("media_json", "TEXT", "媒体列表，JSON 数组中每项含类型、HTTPS 网址和可选的替代文本"),
            new("card_json", "TEXT", "链接预览中选取的字段，存为 JSON"),
            new("article_title", "TEXT", "关联的 X 文章标题"),
            new("client", "TEXT", "X 标注的发布客户端，只保留当前账号自己发布的帖子的客户端"),
            new("edit_ids", "TEXT", "按编辑顺序排列的帖子 ID 数组（JSON）")]),
        new("user", KindShape.State, 1, false, "mixed", "<user_id>",
            "当前账号、作者或关注的用户", "名称和用户名均可能更改", [
            new("user_id", "TEXT", "X 用户 ID"), new("handle", "TEXT", "去掉 @ 的用户名"),
            new("name", "TEXT", "显示名")]),
        new("engagement", KindShape.State, 1, true, "mixed", "<account>/<post_id>",
            "当前账号与帖子的关系", "各标记独立更新，列表缺项时保留原值", [
            new("account", "TEXT", "当前账号的用户 ID"), new("post_id", "TEXT", "X 帖子 ID"),
            new("liked", "INTEGER", "是否点赞（0/1）"), new("bookmarked", "INTEGER", "是否加入书签（0/1）"),
            new("reposted", "INTEGER", "是否转发（0/1）")]),
        new("folder", KindShape.State, 1, true, "mixed", "<account>/<folder_id>",
            "书签文件夹", "删除操作得到确认时写入 gone", [
            new("account", "TEXT", "当前账号的用户 ID"), new("folder_id", "TEXT", "书签集合 ID"),
            new("name", "TEXT", "收藏夹名称")]),
        new("folder_item", KindShape.State, 1, true, "mixed", "<account>/<folder_id>/<post_id>",
            "帖子与书签文件夹的归属关系", "只在明确移除时确认不再属于该收藏夹", [
            new("account", "TEXT", "当前账号的用户 ID"), new("folder_id", "TEXT", "书签集合 ID"),
            new("post_id", "TEXT", "X 帖子 ID"), new("present", "INTEGER", "是否属于该文件夹（0/1）")]),
        new("inbox_message", KindShape.State, 1, false, "mixed", "<account>/<post_id>",
            "他人回复、引用或提及当前账号的帖子",
            "只能观测到用户已加载的通知，帖子内容见 tweet", [
            new("account", "TEXT", "当前账号的用户 ID"),
            new("kind", "TEXT", "互动类型，reply 为回复当前账号的帖子，quote 为引用该帖，mention 为提及"),
            new("post_id", "TEXT", "X 帖子 ID")]),
        new("action", KindShape.Event, 1, false, "notify", "",
            "本浏览器中经 X 确认的操作", "at 是观测到确认响应的时间", [
            new("account", "TEXT", "当前账号的用户 ID", NotNull: true),
            new("action", "TEXT", "操作类型，含 like/unlike、bookmark/unbookmark、repost/unrepost、post/reply/quote/delete、follow/unfollow 或 folder_add/remove/create/rename/delete", NotNull: true),
            new("post_id", "TEXT", "目标帖或新发布帖子的 ID"), new("user_id", "TEXT", "关注对象 ID"),
            new("folder_id", "TEXT", "书签集合 ID")]),
        new("list_read", KindShape.Event, 1, false, "mixed", "",
            "当前账号列表的一页", "按响应顺序保留，排除置顶帖。缺失不能证明已移除", [
            new("account", "TEXT", "当前账号的用户 ID", NotNull: true),
            new("list", "TEXT", "列表类型，取值为 likes、bookmarks、folder、posts（本人的帖子和回复）或 reposts", NotNull: true),
            new("folder_id", "TEXT", "书签集合 ID"),
            new("first_page", "INTEGER", "请求是否未带游标（0/1）", NotNull: true),
            new("post_ids", "TEXT", "按顺序排列的帖子 ID 数组（JSON）", NotNull: true),
            new("sync_id", "TEXT", "在刷新标签页读取时对应的刷新 ID")]),
        SiteSchema.Sync(riskBlocked: false),
    ]);
}
