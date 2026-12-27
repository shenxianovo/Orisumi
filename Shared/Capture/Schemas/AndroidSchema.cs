using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class AndroidSchema
{
    public static StreamSchema Schema { get; } = new("facts", "android", [
        new("app", ObservationKind.Sampled, IdentityScope.Device, true, "poll", "包名",
            "使用记录里出现过的应用", "读到使用记录时才查一次名称，之间的改名看不到", [
                new("name", "TEXT", "当时系统语言下的应用显示名，已卸载或不可见时读不到")
            ]),
        new("clock", ObservationKind.Event, IdentityScope.Device, false, "poll", "", "系统时间和单调时钟的采样",
            "每次运行开始时采样，之后两者的差比上次采样变了至少 1 秒才再记", [
                new("event_kind", "TEXT", "采样原因，snapshot 为运行开始，changed 为时钟变化", NotNull: true),
                new("monotonic_ns", "INTEGER", "开机以来的单调时钟读数，包含休眠", Unit: "ns", NotNull: true)
            ], MinimalEnvelope: true),
        new("system", ObservationKind.Continuous, IdentityScope.Device, true, "poll", "单例，键为空字符串 ''",
            "手机的系统设置", "系统通知变化时立即读，通知没送到时等下一次采集", [
                new("time_zone", "TEXT", "IANA 时区标识"),
                new("screen_width", "INTEGER", "屏幕竖直时的宽度", Unit: "px"),
                new("screen_height", "INTEGER", "屏幕竖直时的高度", Unit: "px")
            ]),
        new("touch_press", ObservationKind.Event, IdentityScope.Device, false, "notify", "", "一根手指从按下到抬起，以观测到的按下时间为起点",
            "滑动只有起点和终点。没有看到抬起时，时长和抬起位置为 NULL", [
                new("finger", "INTEGER", "同时按着的手指各有编号，从 0 开始，抬起后编号会再用", NotNull: true),
                new("x", "REAL", "按下时的横坐标，按当时的屏幕方向，原点在左上角", Unit: "px"),
                new("y", "REAL", "按下时的纵坐标", Unit: "px"),
                new("held_ms", "INTEGER", "观测到的持续时间", Unit: "ms"),
                new("up_x", "REAL", "抬起时的横坐标，沿用按下时的屏幕方向", Unit: "px"),
                new("up_y", "REAL", "抬起时的纵坐标", Unit: "px"),
                new("rotation", "INTEGER", "按下时画面相对竖屏转了几个 90 度，取 0 到 3，同 Surface.ROTATION", NotNull: true)
            ], MinimalEnvelope: true),
        new("usage", ObservationKind.Event, IdentityScope.Device, false, "replay", "",
            "Android 使用情况日志中的一次屏幕、锁屏、开关机或 Activity 生命周期变化",
            "系统只短期保留事件，可能延迟上报。Activity 恢复不代表独占前台。系统没有提供稳定的事件 ID", [
                new("occurred_at", "INTEGER", "系统记录的发生时间", Unit: "utc_ms", NotNull: true),
                new("type", "TEXT", "事件类型，区分屏幕交互、锁屏界面、Activity 和设备启停", NotNull: true),
                new("package_name", "TEXT", "事件所属的包名，未提供时为空串", NotNull: true),
                new("activity", "TEXT", "Activity 类名，未提供时为空串", NotNull: true),
                new("occurrence", "INTEGER", "同一毫秒内类型、包名和类名都相同的第几次事件，从 1 开始", NotNull: true)
            ], MinimalEnvelope: true)
    ]);
}
