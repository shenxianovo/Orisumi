using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class ValorantSchema
{
    public static StreamSchema Schema { get; } = new("facts", "valorant", [
        new("event", ObservationKind.Event, IdentityScope.Device, false, "replay", "",
            "客户端日志中的一次事件。一局可跨多次启动，选人后也可能未进入对局", "", [
                new("edition", "TEXT", "客户端版本，cn 为国服（WeGame），global 为国际服（Riot）", NotNull: true),
                new("launch", "TEXT", "版本和日志打开时间，轮转后的备份沿用这个标识", NotNull: true),
                new("line", "INTEGER", "本次启动的 ShooterGame 日志行号，从 1 开始", NotNull: true),
                new("kind", "TEXT", "客户端操作、对局流程、回合或结算信号", NotNull: true),
                new("logged_at", "INTEGER", "日志行的 UTC 时间，或按文件头时差换算的日志打开时间", Unit: "utc_ms", NotNull: true),
                new("match_id", "TEXT", "客户端提供的对局或选人阶段 ID，可能未知"),
                new("party_id", "TEXT", "操作指向的队伍 ID，无法据此确认队伍成员"),
                new("content", "TEXT", "提取的字段，存为 JSON。地图、模式和英雄用内部名，回合从 0 编号，队伍取自客户端的队伍频道")],
            MinimalEnvelope: true),
        new("source_file", ObservationKind.Continuous, IdentityScope.Device, true, "replay", "launch",
            "ShooterGame 日志轮转前后的位置和生命周期", "", [
                new("path", "TEXT", "观测到的源文件路径"),
                new("kind", "TEXT", "文件状态变化类型"),
                new("file_identity", "TEXT", "物理文件标识"),
                new("previous_offset", "INTEGER", "变化前最后提交的字节偏移量"),
                new("observed_length", "INTEGER", "观测到的文件长度（字节）")]),
    ]);
}
