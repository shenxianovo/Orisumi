using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class XiaomiSchema
{
    public static StreamSchema Schema { get; } = new("facts", "xiaomi", [
        new("sample", ObservationKind.Event, IdentityScope.Account, false, "replay", "",
            "小米运动健康记录的一个版本，按账号、指标、运动键、sid 和来源时间识别，睡眠用 content 中的 bedtime 代替来源时间。优先取 updated_at 最新的版本，相同时依次按 at、流 ID、seq 取最大值",
            "云端快照可能延迟或修订，sid 可能重复。缺测不能当作零，来源不提供删除通知", [
                new("account", "TEXT", "小米账号 ID 的 SHA-256 摘要", NotNull: true),
                new("metric", "TEXT", "小米数据键，运动记录使用 sport", NotNull: true),
                new("sport_key", "TEXT", "运动记录的原始键，来源可能未提供"),
                new("sid", "TEXT", "小米提供的来源标识，可能缺失"),
                new("sampled_at", "INTEGER", "小米报告的记录时间，日汇总可能使用当地零点", Unit: "utc_ms", NotNull: true),
                new("updated_at", "INTEGER", "该版本在云端的最后修改时间", Unit: "utc_ms"),
                new("zone_name", "TEXT", "小米提供的记录时区名"),
                new("zone_offset", "INTEGER", "相对 UTC 的偏移量（秒）"),
                new("content", "TEXT", "测量值或汇总值，存为 JSON。来源提供睡眠阶段时包含嵌套的阶段数据", NotNull: true)
            ], MinimalEnvelope: true)
    ]);
}
