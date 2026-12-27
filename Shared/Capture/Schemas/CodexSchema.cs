using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class CodexSchema
{
    public static StreamSchema Schema { get; } = new("facts", "codex", [
        new("thread", ObservationKind.Sampled, IdentityScope.Device, true, "mixed", "thread_id",
            "线程继承关系、rollout 元数据和采样得到的应用状态", "", [
                new("created_at", "INTEGER", "创建时间", Unit: "utc_ms"),
                new("cwd", "TEXT", "工作目录"),
                new("git_branch", "TEXT", "Git 分支"),
                new("git_sha", "TEXT", "Git 提交的 SHA"),
                new("git_origin_url", "TEXT", "Git 远端地址"),
                new("source", "TEXT", "来源"),
                new("originator", "TEXT", "发起方"),
                new("parent_thread", "TEXT", "父线程 ID", EmptyMeaning: "根线程"),
                new("name", "TEXT", "名称", EmptyMeaning: "未命名"),
                new("archived", "INTEGER", "是否归档"),
                new("pinned", "INTEGER", "是否置顶")]),
        new("turn", ObservationKind.Continuous, IdentityScope.Device, false, "replay", "<thread_id>/<turn_id>",
            "轮次的生命周期和执行上下文", "", [
                new("thread", "TEXT", "线程 ID"),
                new("started_at", "INTEGER", "开始时间", Unit: "utc_ms"),
                new("ended_at", "INTEGER", "结束时间", Unit: "utc_ms"),
                new("status", "TEXT", "状态"),
                new("context_json", "TEXT", "以 JSON 保存的部分轮次设置")]),
        new("item", ObservationKind.Event, IdentityScope.Device, false, "replay", "",
            "rollout 事件及提取的条目内容", "", [
                new("thread", "TEXT", "线程 ID", NotNull: true),
                new("turn_id", "TEXT", "轮次 ID"),
                new("kind", "TEXT", "源记录类型", NotNull: true),
                new("item_id", "TEXT", "rollout 条目 ID"),
                new("item_type", "TEXT", "条目类型"),
                new("call_id", "TEXT", "工具调用 ID"),
                new("recorded_at", "INTEGER", "记录时间", Unit: "utc_ms"),
                new("started_at", "INTEGER", "开始时间", Unit: "utc_ms"),
                new("completed_at", "INTEGER", "完成时间", Unit: "utc_ms"),
                new("content", "TEXT", "从原始记录提取的 JSON。UserMessage、AgentMessage 的 parts 按原顺序列出 text、image、document 块，text 为正文，ref 为本地路径或文件 ID，媒体和链接保留在 raw_zstd"),
                new("raw_zstd", "BLOB", "用 Zstandard 压缩的对话 JSON"),
                new("src", "TEXT", "源文件和行号")], MinimalEnvelope: true),
        new("usage", ObservationKind.Event, IdentityScope.Device, false, "replay", "",
            "每个线程中各响应的用量", "同一响应的模型名补上或变化时会再记一行，汇总时每个响应只取最后一行", [
                new("thread", "TEXT", "线程 ID", NotNull: true),
                new("turn_id", "TEXT", "轮次 ID"),
                new("response_id", "TEXT", "模型响应 ID", NotNull: true),
                new("recorded_at", "INTEGER", "记录时间", Unit: "utc_ms"),
                new("model", "TEXT", "模型"),
                new("input_tokens", "INTEGER", "来源报告的输入 token 数"),
                new("cache_read_tokens", "INTEGER", "从缓存读取的 token 数"),
                new("cache_write_tokens", "INTEGER", "写入缓存的 token 数"),
                new("output_tokens", "INTEGER", "输出 token 数"),
                new("reasoning_tokens", "INTEGER", "推理 token 数"),
                new("total_tokens", "INTEGER", "token 总数")], MinimalEnvelope: true),
        new("source_file", ObservationKind.Continuous, IdentityScope.Device, true, "replay", "rollout_name",
            "rollout 文件的生命周期", "", [
                new("path", "TEXT", "观测到的源文件路径"),
                new("kind", "TEXT", "文件状态变化类型"),
                new("file_identity", "TEXT", "物理文件标识"),
                new("previous_offset", "INTEGER", "变化前最后提交的字节偏移量"),
                new("observed_length", "INTEGER", "观测到的文件长度（字节）")]),
    ]);
}
