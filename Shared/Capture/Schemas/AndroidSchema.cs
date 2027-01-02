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
        new("location", ObservationKind.Event, IdentityScope.Device, false, "notify", "",
            "一次定位观测，来自被动接收或后台唤醒主动取点",
            "原样保存系统返回的坐标与精度，不做坐标系转换；休眠期间可能缺少主动取点，两次定位之间不推定停留在原地", [
                new("fixed_at", "INTEGER", "系统报告的定位时刻", Unit: "utc_ms", NotNull: true),
                new("elapsed_realtime_ns", "INTEGER", "本次开机以来该定位对应的单调时钟读数，用于去重同一缓存定位", Unit: "ns", NotNull: true),
                new("provider", "TEXT", "系统给出的定位供应商，如 fused、network、gps", NotNull: true),
                new("trigger", "TEXT", "获取方式，passive 为被动接收，poll 为主动取点", NotNull: true),
                new("latitude", "REAL", "原始纬度", Unit: "deg", NotNull: true),
                new("longitude", "REAL", "原始经度", Unit: "deg", NotNull: true),
                new("accuracy_m", "REAL", "68% 置信水平下的水平误差半径", Unit: "m"),
                new("altitude_m", "REAL", "海拔高度，来源未提供时为空", Unit: "m"),
                new("vertical_accuracy_m", "REAL", "垂直精度", Unit: "m"),
                new("speed_mps", "REAL", "移动速度", Unit: "m/s"),
                new("speed_accuracy_mps", "REAL", "速度精度", Unit: "m/s"),
                new("bearing_deg", "REAL", "行进方向角（0 到 360 度）", Unit: "deg"),
                new("bearing_accuracy_deg", "REAL", "方向角精度", Unit: "deg"),
                new("is_mock", "INTEGER", "系统标记是否为模拟定位，0 或 1", NotNull: true)
            ], MinimalEnvelope: true),
        new("media_session", ObservationKind.Continuous, IdentityScope.Device, true, "notify", "媒体会话键（<包名>/<会话标识>）",
            "手机上活跃的媒体播放会话及播放状态",
            "仅在通知监听服务连接期间可见；只记录状态、倍速、曲目信息或显式跳转的变化，不按秒记录播放进度", [
                new("package_name", "TEXT", "发布媒体会话的应用包名", Channel: "media_session"),
                new("state", "TEXT", "播放状态，如 playing、paused、buffering、stopped、none", Channel: "media_session"),
                new("speed", "REAL", "播放倍速", Channel: "media_session"),
                new("position_ms", "INTEGER", "状态变化或跳转时来源报告的播放位置", Unit: "ms", Channel: "media_session"),
                new("title", "TEXT", "当前媒体标题，未提供时为空串", Channel: "media_session"),
                new("artist", "TEXT", "作者或歌手，未提供时为空串", Channel: "media_session"),
                new("album", "TEXT", "专辑或合集名，未提供时为空串", Channel: "media_session"),
                new("duration_ms", "INTEGER", "媒体总时长，未知或直播时为空", Unit: "ms", Channel: "media_session")
            ], HasCleared: true),
        new("notification", ObservationKind.Event, IdentityScope.Device, false, "notify", "",
            "通知栏一条通知的发布、更新或移除，仅记录元数据，不含标题和正文",
            "仅在通知监听服务连接期间可见，断连期间出现又消失的通知无法补回；常驻进行中通知的纯进度刷新不重复记更新", [
                new("occurred_at", "INTEGER", "通知事件发生时刻，发布和更新取系统 postTime，移除取回调时刻", Unit: "utc_ms", NotNull: true),
                new("event_kind", "TEXT", "事件类型：snapshot 为连上时的现存通知，posted 为新发布，updated 为已有通知更新，removed 为移除", NotNull: true),
                new("notification_key", "TEXT", "系统分配的通知唯一键", NotNull: true),
                new("package_name", "TEXT", "发送通知的应用包名", NotNull: true),
                new("channel_id", "TEXT", "通知渠道 ID，未提供时为空"),
                new("category", "TEXT", "通知分类，如 msg、call、transport，未提供时为空"),
                new("group_key", "TEXT", "通知分组键，未提供时为空"),
                new("is_ongoing", "INTEGER", "是否为常驻进行中通知，0 或 1", NotNull: true),
                new("is_group_summary", "INTEGER", "是否为分组汇总通知，0 或 1", NotNull: true),
                new("remove_reason", "TEXT", "仅 removed 时填写，映射系统移除原因，如 click、cancel、app_cancel、timeout")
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
            "Android 使用情况日志中的一次屏幕、锁屏、开关机、Activity 生命周期或媒体播放起止变化",
            "系统只短期保留事件，可能延迟上报。Activity 恢复不代表独占前台。媒体播放起止在 Android 15 及以上可用。系统没有提供稳定的事件 ID", [
                new("occurred_at", "INTEGER", "系统记录的发生时间", Unit: "utc_ms", NotNull: true),
                new("type", "TEXT", "事件类型，区分屏幕交互、锁屏界面、Activity、媒体播放起止和设备启停", NotNull: true),
                new("package_name", "TEXT", "事件所属的包名，未提供时为空串", NotNull: true),
                new("activity", "TEXT", "Activity 类名，未提供时为空串", NotNull: true),
                new("occurrence", "INTEGER", "同一毫秒内类型、包名和类名都相同的第几次事件，从 1 开始", NotNull: true)
            ], MinimalEnvelope: true),
        new("wifi", ObservationKind.Sampled, IdentityScope.Device, true, "poll", "单例，键为空字符串 ''",
            "当前连接的 Wi-Fi 接入点", "仅在采集唤醒时采样，两次读取之间的切换看不到；缺少定位权限或定位关闭时无法读取名称与接入点", [
                new("ssid", "TEXT", "已连接的 Wi-Fi 名称；未连接 Wi-Fi 时为空串，缺少权限或系统隐藏时记入 unknown"),
                new("bssid", "TEXT", "已连接的接入点 MAC 地址；未连接 Wi-Fi 时为空串，缺少权限或系统隐藏时记入 unknown")
            ])
    ]);
}
