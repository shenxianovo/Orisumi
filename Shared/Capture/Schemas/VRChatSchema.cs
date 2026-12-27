using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class VRChatSchema
{
    public static StreamSchema Schema { get; } = new("facts", "vrchat", [
        new("launch", ObservationKind.Continuous, IdentityScope.Device, true, "replay", "log_name",
            "VRChat 的一次启动及观测到的配置", "", [
                new("started_at", "INTEGER", "从日志文件名取得的启动时间", Unit: "utc_ms"),
                new("utc_offset_min", "INTEGER", "启动时本地时间相对 UTC 的偏移（分钟）"),
                new("environment_json", "TEXT", "客户端提供的环境信息"),
                new("settings_json", "TEXT", "按节分组的客户端设置"),
                new("mode", "TEXT", "运行模式，VR 或桌面"),
                new("hmd_model", "TEXT", "头显型号"),
                new("user_id", "TEXT", "登录账号 ID"),
                new("user_name", "TEXT", "登录账号显示名"),
                new("quit_at", "INTEGER", "首条应用退出记录", Unit: "utc_ms"),
                new("device_inferred", "INTEGER", "本次启动的设备由前台应用推断时记 1")]),
        new("event", ObservationKind.Event, IdentityScope.Device, false, "replay", "",
            "VRChat 输出日志中的一次事件", "", [
                new("launch", "TEXT", "去掉扩展名的日志文件名", NotNull: true),
                new("line", "INTEGER", "条目首行的行号，从 1 开始", NotNull: true),
                new("kind", "TEXT", "事件类型", NotNull: true),
                new("logged_at", "INTEGER", "首行的时间戳", Unit: "utc_ms", NotNull: true),
                new("player_id", "TEXT", "来源中的玩家 ID"),
                new("player_name", "TEXT", "玩家显示名"),
                new("location", "TEXT", "当前或目标实例"),
                new("content", "TEXT", "各事件类型特有的字段，存为 JSON")], MinimalEnvelope: true),
        new("source_file", ObservationKind.Continuous, IdentityScope.Device, true, "replay", "log_name",
            "输出日志文件的生命周期", "", [
                new("path", "TEXT", "观测到的源文件路径"),
                new("kind", "TEXT", "文件状态变化类型"),
                new("file_identity", "TEXT", "物理文件标识"),
                new("previous_offset", "INTEGER", "变化前最后提交的字节偏移量"),
                new("observed_length", "INTEGER", "观测到的文件长度（字节）")]),
    ]);
}
