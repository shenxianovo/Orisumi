using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class SyncSchema
{
    public static StreamSchema Schema { get; } = new("facts", "sync", [
        new("session", ObservationKind.Event, IdentityScope.Device, false, "notify", "", "与对端的一次同步会话", "", [
            new("session_id", "TEXT", "关联同步会话的 ID", NotNull: true),
            new("role", "TEXT", "本机角色，发起方或响应方", NotNull: true),
            new("peer_endpoint", "TEXT", "对端地址", NotNull: true),
            new("peer_device_key", "TEXT", "对端设备键"),
            new("peer_instance", "TEXT", "对端实例"),
            new("peer_identity", "TEXT", "对端同步程序的构建标识"),
            new("started_at", "INTEGER", "开始时间", Unit: "utc_ms", NotNull: true),
            new("ended_at", "INTEGER", "结束时间", Unit: "utc_ms", NotNull: true),
            new("outcome", "TEXT", "会话结果，完成、失败、拒绝、繁忙或停止", NotNull: true),
            new("error_code", "TEXT", "会话失败或拒收的稳定错误码"),
            new("error_source", "TEXT", "触发失败或拒收的来源名"),
            new("error", "TEXT", "失败或拒收的说明信息"),
            new("bytes_sent", "INTEGER", "发送的字节数", NotNull: true),
            new("bytes_received", "INTEGER", "接收的字节数", NotNull: true)], MinimalEnvelope: true),
        new("clock_sample", ObservationKind.Event, IdentityScope.Device, false, "notify", "", "与对端一次时钟交换的四个时间戳", "", [
            new("session_id", "TEXT", "关联同步会话的 ID", NotNull: true),
            new("sample_index", "INTEGER", "样本序号", NotNull: true),
            new("local_sent_us", "INTEGER", "发起方发送请求的时间", Unit: "utc_us", NotNull: true),
            new("peer_received_us", "INTEGER", "响应方收到请求的时间", Unit: "utc_us", NotNull: true),
            new("peer_sent_us", "INTEGER", "响应方发送响应的时间", Unit: "utc_us", NotNull: true),
            new("local_received_us", "INTEGER", "发起方收到响应的时间", Unit: "utc_us", NotNull: true)], MinimalEnvelope: true),
        new("transfer", ObservationKind.Event, IdentityScope.Device, false, "notify", "", "一次分段传输决策", "", [
            new("session_id", "TEXT", "关联同步会话的 ID", NotNull: true),
            new("direction", "TEXT", "传输方向，拉取或推送", NotNull: true),
            new("category", "TEXT", "数据类别", NotNull: true),
            new("source", "TEXT", "来源", NotNull: true),
            new("stream_id", "TEXT", "流 ID", NotNull: true),
            new("segment", "TEXT", "含修订号的分段文件名", NotNull: true),
            new("mode", "TEXT", "传输方式，sealed_zstd 为封存文件，hot_pages 为热段差异页", NotNull: true),
            new("outcome", "TEXT", "传输结果，创建、替换、被更高修订取代、拒绝或失败", NotNull: true),
            new("reason_code", "TEXT", "拒收或失败的稳定错误码"),
            new("reason", "TEXT", "原因"),
            new("size_bytes", "INTEGER", "未压缩的快照大小", Unit: "bytes"),
            new("pages", "INTEGER", "页数", NotNull: true),
            new("payload_bytes", "INTEGER", "传输的数据帧有效载荷大小", Unit: "bytes", NotNull: true),
            new("progress_run", "INTEGER", "进度对应的运行 ID"),
            new("progress_seq", "INTEGER", "进度对应的序号"),
            new("progress_at", "INTEGER", "进度对应的时间", Unit: "utc_ms"),
            new("progress_write_version", "INTEGER", "进度对应的写入版本号")], MinimalEnvelope: true),
    ]);
}
