using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class BrowserSchema
{
    public static StreamSchema Schema { get; } = new("facts", "browser", [
        new("browser", ObservationKind.Continuous, IdentityScope.Profile, true, "mixed", "<profile_id>/<browser_session>",
            "浏览器会话及聚焦的窗口", "焦点只在当前浏览器配置内判断", [
                new("browser", "TEXT", "浏览器产品名"), new("profile_id", "TEXT", "扩展安装对应的配置 ID"),
                new("browser_session", "TEXT", "浏览器会话 ID"),
                new("focused_window", "TEXT", "聚焦窗口的键", Channel: "tabs", EmptyMeaning: "没有浏览器窗口聚焦")]),
        new("window", ObservationKind.Continuous, IdentityScope.Profile, true, "mixed", "<profile_id>/<browser_session>/w/<window_id>",
            "浏览器窗口及其活动标签页", "窗口 ID 只在本次会话内有效", [
                new("browser_key", "TEXT", "所属浏览器的键"), new("window_id", "INTEGER", "浏览器窗口 ID"),
                new("active_tab", "TEXT", "活动标签页的键", Channel: "tabs", EmptyMeaning: "没有活动标签页")]),
        new("tab", ObservationKind.Continuous, IdentityScope.Profile, true, "mixed", "<profile_id>/<browser_session>/t/<tab_id>",
            "标签页位置和页面信息", "标签页 ID 只在本次会话内有效", [
                new("window", "TEXT", "所属窗口的键", Channel: "tabs", EmptyMeaning: "标签页已脱离窗口或正在拖动"),
                new("url", "TEXT", "标签页网址", Channel: "tabs", EmptyMeaning: "网址为空"),
                new("title", "TEXT", "标签页标题", Channel: "tabs", EmptyMeaning: "标题为空")]),
        new("download", ObservationKind.Continuous, IdentityScope.Profile, true, "mixed", "<browser>/<profile_id>/<download_id>",
            "下载记录和传输状态", "快照只能看到浏览器仍保留的记录", [
                new("url", "TEXT", "请求的网址"), new("started_at", "INTEGER", "下载开始时间", Unit: "utc_ms"),
                new("final_url", "TEXT", "重定向后的最终网址"),
                new("total_bytes", "INTEGER", "来源报告的下载大小", Unit: "bytes"), new("mime_type", "TEXT", "响应的 MIME 类型"),
                new("state", "TEXT", "下载状态，in_progress 为进行中，complete 为完成，interrupted 为中断"),
                new("ended_at", "INTEGER", "下载结束时间", Unit: "utc_ms"), new("local_path", "TEXT", "本地文件名")], HasCleared: true),
        new("bookmark", ObservationKind.Continuous, IdentityScope.Profile, true, "mixed", "<browser>/<profile_id>/<bookmark_id>",
            "书签树节点", "最近使用时间从快照中采样", [
                new("node_kind", "TEXT", "节点类型，root 为根，folder 为文件夹，bookmark 为书签"), new("added_at", "INTEGER", "节点创建时间", Unit: "utc_ms"),
                new("parent", "TEXT", "父书签节点的键", EmptyMeaning: "根节点"), new("title", "TEXT", "节点标题", EmptyMeaning: "标题为空"),
                new("url", "TEXT", "收藏的网址", EmptyMeaning: "没有网址"), new("last_used_at", "INTEGER", "最近使用时间", Unit: "utc_ms")]),
        new("page", ObservationKind.Sampled, IdentityScope.Profile, false, "replay", "<browser>/<profile_id>/<url>", "历史记录中的页面标题", "标题以读取历史记录时为准", [
            new("browser", "TEXT", "浏览器产品名"), new("profile_id", "TEXT", "扩展安装对应的配置 ID"), new("url", "TEXT", "历史记录中的网址"),
            new("title", "TEXT", "页面标题", EmptyMeaning: "标题为空")]),
        new("visit", ObservationKind.Event, IdentityScope.Profile, false, "replay", "", "浏览器历史里保留的单次访问", "回放前历史记录可能已被移除", [
            new("browser", "TEXT", "浏览器产品名", NotNull: true), new("profile_id", "TEXT", "扩展安装对应的配置 ID", NotNull: true),
            new("visit_id", "TEXT", "浏览器访问记录 ID", NotNull: true), new("visited_at", "INTEGER", "访问时间", Unit: "utc_ms", NotNull: true),
            new("url", "TEXT", "访问的网址", NotNull: true), new("transition", "TEXT", "导航方式"),
            new("referring_visit_id", "TEXT", "引发本次访问的访问记录 ID", EmptyMeaning: "无"), new("is_local", "INTEGER", "是否在本机访问（0/1）")], MinimalEnvelope: true),
        new("site_sync", ObservationKind.Event, IdentityScope.Profile, false, "mixed", "", "站点后台补读", "按浏览器配置、网址和起止时间识别后台访问", [
            new("site", "TEXT", "补读站点，x 或 bilibili", NotNull: true),
            new("profile_id", "TEXT", "扩展安装对应的配置 ID", NotNull: true),
            .. SiteSchema.Sync(riskBlocked: true).Fields]),
        new("rejected_delivery", ObservationKind.Event, IdentityScope.Profile, false, "mixed", "", "被永久拒收的扩展投递", "只能确认身份可识别的投递", [
            new("profile_id", "TEXT", "扩展安装对应的配置 ID", NotNull: true), new("queue_id", "TEXT", "发件队列 ID", NotNull: true),
            new("sequence", "INTEGER", "发件队列序号", NotNull: true), new("scope", "TEXT", "投递范围", NotNull: true),
            new("payload_json", "TEXT", "原始投递内容", NotNull: true), new("error", "TEXT", "拒收原因", NotNull: true)], MinimalEnvelope: true)
    ]);
}
