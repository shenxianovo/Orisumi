using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class BilibiliSchema
{
    private static readonly FieldSpec Account = new("account", "TEXT", "当前账号的 mid");
    private static readonly FieldSpec MediaKey = new("media_key", "TEXT", "媒体标识，格式为 av:<aid>、ep:<epid>、pgc:<season_id>、cv:<cvid> 或 fav<type>:<id>");
    private static readonly FieldSpec Target = new("target", "TEXT", "关注对象，格式为 mid:<mid> 或 pgc:<season_id>");
    private static readonly FieldSpec FolderId = new("folder_id", "TEXT", "收藏夹 ID");
    private static readonly FieldSpec Cid = new("cid", "TEXT", "视频分 P 的 cid");
    private static readonly FieldSpec Page = new("page", "INTEGER", "分 P 序号，从 1 开始");
    private static readonly FieldSpec Oid = new("oid", "TEXT", "来源对象 ID");
    private static readonly FieldSpec OidType = new("oid_type", "INTEGER", "来源对象类型码");
    private static readonly FieldSpec RootId = new("root_id", "TEXT", "评论串的根评论 ID", EmptyMeaning: "没有上级评论");

    public static IReadOnlyList<string> SyncResults { get; } = [.. SiteSchema.CommonSyncResults, "risk_blocked"];

    public static StreamSchema Schema { get; } = new("facts", "bilibili", [
        new("media", ObservationKind.Sampled, IdentityScope.Global, false, "mixed", "<media_key>",
            "与当前账号有关的媒体", "列表返回的元数据可能不完整", [
            MediaKey, new("bvid", "TEXT", "视频 BV 号"), new("season_id", "TEXT", "剧集 ID"),
            new("title", "TEXT", "媒体标题"), new("description", "TEXT", "媒体简介", EmptyMeaning: "简介为空"),
            new("author_id", "TEXT", "UP 主的 mid"), new("category", "TEXT", "分区名"),
            new("tags_json", "TEXT", "标签名组成的 JSON 数组"), new("duration_ms", "INTEGER", "总时长", Unit: "ms"),
            new("published_at", "INTEGER", "发布时间", Unit: "utc_ms"), new("part_count", "INTEGER", "分 P 数量")]),
        new("part", ObservationKind.Sampled, IdentityScope.Global, false, "mixed", "<cid>",
            "视频的单个分 P", "分 P 信息可能在播放后才取得", [
            Cid, MediaKey, Page, new("title", "TEXT", "分 P 标题"), new("duration_ms", "INTEGER", "分 P 时长", Unit: "ms")]),
        new("user", ObservationKind.Sampled, IdentityScope.Global, false, "mixed", "<mid>",
            "当前账号、作者、消息发送者或关注的用户", "显示名可以更改", [
            new("mid", "TEXT", "B 站用户 ID"), new("name", "TEXT", "显示名")]),
        new("history_item", ObservationKind.Sampled, IdentityScope.Account, false, "mixed", "<account>/<business>:<oid>",
            "对象最新的一条历史记录", "viewed_at 更新不一定代表再次打开，不含直播", [
            Account, new("business", "TEXT", "历史记录的业务类型"), MediaKey, Cid, Page,
            new("viewed_at", "INTEGER", "B 站报告的最近观看时间", Unit: "utc_ms"),
            new("progress_ms", "INTEGER", "来源报告的播放进度", Unit: "ms"),
            new("finished", "INTEGER", "是否标记为已看完（0/1）"), new("device_type", "INTEGER", "来源报告的设备码")]),
        new("engagement", ObservationKind.Sampled, IdentityScope.Account, true, "mixed", "<account>/<media_key>",
            "当前账号与媒体的关系", "各字段独立更新，列表里找不到某项时保留已有值", [
            SiteSchema.RequestedAt,
            Account, MediaKey, new("liked", "INTEGER", "是否点赞（0/1）"), new("coins", "INTEGER", "已知投币数"),
            new("coined_at", "INTEGER", "最近投币列表报告的投币时间", Unit: "utc_ms"),
            new("favorited", "INTEGER", "是否至少在一个收藏夹中（0/1）")]),
        new("folder", ObservationKind.Sampled, IdentityScope.Account, true, "mixed", "<account>/<folder_id>",
            "当前账号的收藏夹", "列表中缺失不能证明已删除", [
            SiteSchema.RequestedAt,
            Account, FolderId, new("name", "TEXT", "收藏夹名称"), new("private", "INTEGER", "是否私密（0/1）")]),
        new("folder_item", ObservationKind.Sampled, IdentityScope.Account, true, "mixed", "<account>/<folder_id>/<media_key>",
            "媒体与收藏夹的归属关系", "只在明确移除时确认不再属于该收藏夹", [
            SiteSchema.RequestedAt,
            Account, FolderId, MediaKey, new("present", "INTEGER", "是否在收藏夹中（0/1）"),
            new("favorited_at", "INTEGER", "列表报告的加入时间", Unit: "utc_ms")], HasCleared: true),
        new("follow", ObservationKind.Sampled, IdentityScope.Account, true, "mixed", "<account>/<target>",
            "当前账号关注的 UP 主或追的剧集", "列表只能确认已关注的对象", [
            SiteSchema.RequestedAt,
            Account, Target, new("present", "INTEGER", "是否关注（0/1）"),
            new("followed_at", "INTEGER", "列表报告的关注时间，剧集不提供", Unit: "utc_ms")], HasCleared: true),
        new("comment", ObservationKind.Sampled, IdentityScope.Global, false, "mixed", "<rpid>",
            "当前账号的评论，或其回复的直接父评论", "确认删除时写入 gone，包括跨段删除", [
            new("rpid", "TEXT", "评论本身的 ID"), Oid, OidType, MediaKey, RootId,
            new("parent_id", "TEXT", "父评论 ID", EmptyMeaning: "没有父评论"), new("author_id", "TEXT", "作者的 mid"),
            new("text", "TEXT", "评论正文"), new("created_at", "INTEGER", "评论时间", Unit: "utc_ms")]),
        new("inbox_message", ObservationKind.Sampled, IdentityScope.Account, false, "mixed", "<account>/<kind>/<id>",
            "消息中心的回复或提及", "只能观测到用户已加载的消息", [
            Account, new("kind", "TEXT", "消息类型，reply 为回复，at 为提及"), new("message_id", "TEXT", "消息 ID"),
            new("sender_id", "TEXT", "发送者的 mid"), new("happened_at", "INTEGER", "消息时间", Unit: "utc_ms"),
            Oid, OidType, MediaKey, new("source_id", "TEXT", "来源条目 ID"), new("target_id", "TEXT", "目标条目 ID"), RootId,
            new("source_text", "TEXT", "回复或提及的正文"), new("target_text", "TEXT", "被回复的评论正文"), new("title", "TEXT", "关联标题")]),
        new("playback", ObservationKind.Event, IdentityScope.Account, false, "notify", "",
            "播放设置不变的一段连续播放",
            "身份字段可能未知。正常播放时每 15 秒保存进度，中断后只能确认到最后一次保存成功的时刻", [
            Account with { NotNull = true }, MediaKey, new("bvid", "TEXT", "实际观测到的视频 BV 号，可先于媒体标识确定"), Cid, Page,
            new("identity_issue", "TEXT", "播放结束时仍无法确认视频或分 P 的原因"),
            new("identity_candidates_json", "TEXT", "身份未定时各来源的候选标识、分 P 和时长（毫秒），不含原始地址"),
            new("play_id", "TEXT", "播放实例 UUID", NotNull: true),
            new("browser_session", "TEXT", "原浏览器会话 ID", NotNull: true),
            new("tab_id", "INTEGER", "浏览器标签页 ID", NotNull: true),
            new("started_at", "INTEGER", "区间起点", Unit: "utc_ms", NotNull: true),
            new("ended_at", "INTEGER", "区间终点或上次保存的观测时间", Unit: "utc_ms", NotNull: true),
            new("from_ms", "INTEGER", "起始播放位置", Unit: "ms", NotNull: true),
            new("to_ms", "INTEGER", "跳转前最后的连续播放位置", Unit: "ms", NotNull: true),
            new("rate", "REAL", "播放倍速", NotNull: true),
            new("muted", "INTEGER", "播放器是否静音（0/1）", NotNull: true),
            new("visible", "INTEGER", "页面是否可见（0/1）", NotNull: true),
            new("end", "TEXT", "结束原因，取值为 pause、seek、rate、muted、visibility、source、ended、leave 或 lost", NotNull: true)]),
        new("action", ObservationKind.Event, IdentityScope.Account, false, "notify", "",
            "本浏览器中经 B 站确认的操作", "每个收藏夹的变化各记一行，三连按成功项分记，默认收藏可无收藏夹 ID", [
            Account with { NotNull = true },
            SiteSchema.RequestedAt,
            new("operation", "TEXT", "来源原始操作标识，如一键三连。单独操作或历史行可为空"),
            new("action", "TEXT", "操作类型，含 like/unlike、coin、favorite/unfavorite、follow/unfollow、follow_season/unfollow_season、comment/reply/comment_delete", NotNull: true),
            MediaKey, Target, FolderId, new("comment_id", "TEXT", "评论 ID"), new("coins", "INTEGER", "本次操作花费的硬币数")]),
        new("list_read", ObservationKind.Event, IdentityScope.Account, false, "mixed", "",
            "当前账号列表的一页", "保留响应顺序，缺失不能证明已移除", [
            SiteSchema.RequestedAt,
            Account with { NotNull = true }, new("list", "TEXT", "列表类型，取值为 history、folders、folder、likes、coins、seasons、followings、reply 或 at", NotNull: true),
            FolderId, new("first_page", "INTEGER", "是否为第一页（0/1）", NotNull: true),
            new("keys_json", "TEXT", "按顺序排列的 JSON 数组，元素为历史记录的 business:oid、收藏夹 ID、媒体标识、关注对象或消息 ID", NotNull: true),
            new("sync_id", "TEXT", "后台标签页这次刷新的 UUID")]),
        SiteSchema.Sync(SyncResults),
    ]);
}
