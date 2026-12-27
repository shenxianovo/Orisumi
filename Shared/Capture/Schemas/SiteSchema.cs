using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

internal static class SiteSchema
{
    internal static readonly FieldSpec StartedAt = new(SegmentSchema.StartedAtColumn, "INTEGER", "请求开始时间，用于排除晚到的旧响应", Unit: "utc_ms");

    internal static KindSpec Sync(bool riskBlocked) =>
        new("sync", ObservationKind.Event, IdentityScope.Account, false, "mixed", "",
            "一次后台列表刷新", "按运行时的浏览器配置、网址和含两端的时间区间匹配访问。跳过刷新时没有标签页", [
            new("sync_id", "TEXT", "刷新 UUID", NotNull: true),
            new("trigger", "TEXT", "触发方式，alarm 为定时，manual 为手动", NotNull: true),
            new("browser_session", "TEXT", "Chrome 会话 ID", NotNull: true),
            new("tab_id", "INTEGER", "后台 Chrome 标签页 ID"),
            new("started_at", "INTEGER", "刷新开始时间", Unit: "utc_ms", NotNull: true),
            new("ended_at", "INTEGER", "刷新结束时间", Unit: "utc_ms", NotNull: true),
            new("urls_json", "TEXT", "导航到的 HTTPS 网址组成的 JSON 数组", NotNull: true),
            new("result", "TEXT", riskBlocked
                ? "刷新结果，取值为 anchor_reached、anchor_missing、empty、failed、risk_blocked、skipped_no_account 或 skipped_no_window"
                : "刷新结果，取值为 anchor_reached、anchor_missing、empty、failed、skipped_no_account 或 skipped_no_window", NotNull: true)]);
}
