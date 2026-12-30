using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class SiteSchema
{
    internal static readonly FieldSpec RequestedAt = new(FieldObservation.RequestedAtColumn, "INTEGER", "请求开始时间，用于排除晚到的旧响应", Unit: "utc_ms");

    internal static IReadOnlyList<string> CommonSyncResults { get; } =
        ["anchor_reached", "anchor_missing", "empty", "failed", "skipped_no_account", "skipped_no_window"];

    internal static KindSpec Sync(IReadOnlyList<string> results) =>
        new("sync", ObservationKind.Event, IdentityScope.Profile, false, "mixed", "",
            "一次后台补读任务", "只记录站点补读的起止和结果，不含浏览器标签页与网址", [
            new("sync_id", "TEXT", "补读 UUID", NotNull: true),
            new("trigger", "TEXT", "触发方式，alarm 为定时，manual 为手动", NotNull: true),
            new("started_at", "INTEGER", "补读开始时间", Unit: "utc_ms", NotNull: true),
            new("ended_at", "INTEGER", "补读结束时间", Unit: "utc_ms", NotNull: true),
            new("result", "TEXT", $"补读结果，取值为 {string.Join("、", results.SkipLast(1))} 或 {results[^1]}", NotNull: true)]);
}
