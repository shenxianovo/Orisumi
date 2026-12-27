using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class DesktopSchema
{
    public static StreamSchema For(string source) => source is "macos" or "windows"
        ? new("facts", source, Kinds) : throw new ArgumentOutOfRangeException(nameof(source));

    private static readonly KindSpec[] Kinds =
    [
        new("process", ObservationKind.Continuous, IdentityScope.Device, true, "mixed", "进程实例的键",
            "观测到的应用进程和平台属性", "进程身份取决于可读取的进程信息", [
                new("pid", "INTEGER", "操作系统进程 ID"),
                new("app_id", "TEXT", "应用的 Bundle ID 或 AUMID", EmptyMeaning: "没有应用 ID"),
                new("app_name", "TEXT", "应用显示名", EmptyMeaning: "未命名"),
                new("executable_path", "TEXT", "可执行文件路径", EmptyMeaning: "无"),
                new("launched_at", "INTEGER", "进程启动时间", Unit: "utc_ms"),
                new("policy", "TEXT", "macOS 激活策略，取值为 regular、accessory 或 prohibited", Channel: "applications"),
                new("on_taskbar", "INTEGER", "Windows 进程是否有任务栏窗口（0/1）", Channel: "applications"),
                new("elevated", "INTEGER", "Windows 令牌是否已提升权限（0/1）")]),
        new("window", ObservationKind.Continuous, IdentityScope.Device, true, "mixed", "聚焦窗口实例的键",
            "一次连续聚焦期间的窗口", "能否读取标题取决于窗口访问权限", [
                new("process", "TEXT", "所属进程的键", Channel: "windows", EmptyMeaning: "无"),
                new("hwnd", "INTEGER", "Windows 窗口句柄"),
                new("title", "TEXT", "观测到的窗口标题", Channel: "window_title", EmptyMeaning: "窗口标题为空")]),
        new("focus", ObservationKind.Continuous, IdentityScope.Device, true, "notify", "单例，键为空字符串 ''",
            "前台应用和聚焦窗口", "应用和窗口的观测可能分开到达", [
                new("process", "TEXT", "前台进程的键", Channel: "applications", EmptyMeaning: "没有前台应用"),
                new("window", "TEXT", "聚焦窗口的键", Channel: "windows", EmptyMeaning: "没有聚焦窗口")]),
        new("system", ObservationKind.Continuous, IdentityScope.Device, true, "mixed", "单例，键为空字符串 ''",
            "桌面会话、电源、空闲状态和时区", "只在活动状态切换时采样空闲时长", [
                new("locked", "INTEGER", "会话是否锁定（0/1）", Channel: "screen_lock"),
                new("display_asleep", "INTEGER", "显示器是否休眠（0/1）", Channel: "display_sleep"),
                new("asleep", "INTEGER", "系统是否休眠（0/1）", Channel: "system_sleep"),
                new("user_active", "INTEGER", "用户会话是否活跃（0/1）", Channel: "user_session"),
                new("afk_state", "TEXT", "活动状态，active 为活跃，idle 为空闲", Channel: "afk"),
                new("idle_ms", "INTEGER", "距上次输入的时间", Unit: "ms", Channel: "afk"),
                new("time_zone", "TEXT", "系统时区标识", Channel: "time_zone"),
                new("tz_kind", "TEXT", "时区标识体系，取值为 iana 或 windows", Channel: "time_zone"),
                new("afk_estimated", "INTEGER", "本次活动状态由输入时间估算时记 1", Channel: "afk")]),
        new("audio_session", ObservationKind.Continuous, IdentityScope.Device, true, "poll", "音频进程或会话的键",
            "音频客户端的身份和活动", "首个样本之后才可能得知所属进程", [
                new("direction", "TEXT", "音频方向，输入、输出或双向"),
                new("endpoint", "TEXT", "Windows 音频端点 ID"),
                new("endpoint_name", "TEXT", "端点显示名"),
                new("session_identifier", "TEXT", "WASAPI 会话标识"),
                new("session_instance", "TEXT", "WASAPI 会话实例标识"),
                new("object_id", "INTEGER", "CoreAudio 对象 ID"),
                new("pid", "INTEGER", "客户端进程 ID"),
                new("launched_at", "INTEGER", "客户端进程启动时间", Unit: "utc_ms"),
                new("app_id", "TEXT", "客户端的 Bundle ID 或 AUMID"),
                new("app_name", "TEXT", "客户端应用名"),
                new("executable_path", "TEXT", "客户端可执行文件路径"),
                new("elevated", "INTEGER", "Windows 客户端令牌是否已提升权限（0/1）"),
                new("process", "TEXT", "归属的应用进程键", EmptyMeaning: "未能确定归属"),
                new("input_active", "INTEGER", "麦克风是否活跃（0/1）", Channel: "microphone"),
                new("output_active", "INTEGER", "音频输出是否活跃（0/1）", Channel: "audio_output")]),
        new("camera", ObservationKind.Continuous, IdentityScope.Device, true, "poll", "规范化的摄像头设备键",
            "摄像头身份及观测到的运行状态", "Windows 通过枚举确认设备是否存在", [
                new("uid", "TEXT", "设备 UID 或 Windows 接口 ID"),
                new("instance_id", "TEXT", "Windows 设备实例 ID"),
                new("object_id", "INTEGER", "macOS 设备对象 ID"),
                new("name", "TEXT", "摄像头显示名"),
                new("running", "INTEGER", "摄像头是否运行（0/1）", Channel: "camera")]),
        new("capability_access", ObservationKind.Continuous, IdentityScope.Device, true, "poll", "<capability>/<pkg|nonpkg>/<canonical_entry_key>",
            "Windows 权限记录中的设备访问情况", "只能看到当前用户可读的注册表项", [
                new("capability", "TEXT", "访问的设备，webcam 为摄像头，microphone 为麦克风"),
                new("is_packaged", "INTEGER", "是否为打包应用（0/1）"),
                new("entry_key", "TEXT", "注册表项原名"),
                new("in_use", "INTEGER", "设备是否正在使用（0/1）"),
                new("started_ft", "INTEGER", "上次开始使用时间，格式为 Windows FILETIME"),
                new("stopped_ft", "INTEGER", "上次停止使用时间，格式为 Windows FILETIME")], HasCleared: true),
        new("clock", ObservationKind.Event, IdentityScope.Device, false, "notify", "", "系统时间和单调时钟的采样", "在启动和时钟变化时采样", [
            new("event_kind", "TEXT", "采样原因", NotNull: true),
            new("monotonic_ns", "INTEGER", "单调时钟读数", Unit: "ns", NotNull: true)], MinimalEnvelope: true),
        new("key_press", ObservationKind.Event, IdentityScope.Device, false, "notify", "", "一次按键，以观测到的按下时间为起点", "只有观测到松开时才有持续时间", [
            new("code", "INTEGER", "平台按键码", NotNull: true),
            new("scan_code", "INTEGER", "Windows 扫描码"),
            new("is_extended", "INTEGER", "Windows 扩展键标志"),
            new("mods", "INTEGER", "按下时的修饰键组合，未记录时为 NULL"),
            new("held_ms", "INTEGER", "观测到的持续时间", Unit: "ms")], MinimalEnvelope: true),
        new("mouse_press", ObservationKind.Event, IdentityScope.Device, false, "notify", "", "一次鼠标按键，以观测到的按下时间为起点", "松开时间和光标位置可能未知", [
            new("button", "INTEGER", "平台鼠标按钮编号", NotNull: true),
            new("x", "REAL", "按下时的横坐标"), new("y", "REAL", "按下时的纵坐标"),
            new("held_ms", "INTEGER", "观测到的持续时间", Unit: "ms"),
            new("up_x", "REAL", "松开时的横坐标"), new("up_y", "REAL", "松开时的纵坐标")], MinimalEnvelope: true)
    ];
}
