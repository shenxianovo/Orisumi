using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class ClaudeSchema
{
    public static StreamSchema Schema { get; } = new("facts", "claude", [
        new("session", KindShape.State, true, "replay", "session_id",
            "会话的继承关系、观测到的标题和客户端版本", "", [
                new("parent_session", "TEXT", "父会话 ID", EmptyMeaning: "根会话"),
                new("derived_from", "TEXT", "直接或间接延续的会话，存为无固定顺序的 {id, via} JSON 数组，via 取 clear、compact、fork 或 subprocess"),
                new("client_version", "TEXT", "写入主对话记录的 Claude Code 版本"),
                new("custom_title", "TEXT", "自定义标题", EmptyMeaning: "未设置"),
                new("ai_title", "TEXT", "自动生成的会话标题", EmptyMeaning: "未设置")]),
        new("pull_request", KindShape.State, true, "replay", "<session_id>/<url>",
            "会话关联的拉取请求，每个请求在每个会话中只记一次", "", [
                new("session", "TEXT", "会话 ID"),
                new("url", "TEXT", "拉取请求网址"),
                new("repository", "TEXT", "仓库名，格式为 owner/name"),
                new("number", "INTEGER", "拉取请求编号"),
                new("linked_at", "INTEGER", "首次关联时间", Unit: "utc_ms")]),
        new("event", KindShape.Event, false, "replay", "",
            "对话事件及提取的消息或工具元数据", "", [
                new("session", "TEXT", "会话 ID", NotNull: true),
                new("uuid", "TEXT", "事件 UUID", NotNull: true),
                new("parent_uuid", "TEXT", "上一事件的 UUID", EmptyMeaning: "链首"),
                new("row_type", "TEXT", "记录类型"),
                new("block_type", "TEXT", "内容块类型"),
                new("created_at", "INTEGER", "创建时间", Unit: "utc_ms"),
                new("cwd", "TEXT", "工作目录"),
                new("git_branch", "TEXT", "Git 分支"),
                new("entrypoint", "TEXT", "启动入口"),
                new("response_id", "TEXT", "模型响应 ID"),
                new("prompt_source", "TEXT", "提示词来源"),
                new("permission_mode", "TEXT", "权限模式"),
                new("tool_use_id", "TEXT", "工具调用 ID"),
                new("is_sidechain", "INTEGER", "是否为支链或子 Agent 事件（0/1）", NotNull: true),
                new("agent_id", "TEXT", "子 Agent ID"),
                new("content", "TEXT", "从原始记录中提取的内容。可见对话的 parts 按原顺序列出全部可见块 {type, text, ref}，type 取 text、image 或 document，ref 是媒体的文件 ID，媒体本身在 raw_zstd"),
                new("raw_zstd", "BLOB", "用 Zstandard 压缩的对话 JSON"),
                new("src", "TEXT", "源文件和行号")], MinimalEnvelope: true),
        new("usage", KindShape.Event, false, "replay", "",
            "流式响应片段报告的 token 总量", "", [
                new("session", "TEXT", "会话 ID", NotNull: true),
                new("response_id", "TEXT", "模型响应 ID", NotNull: true),
                new("recorded_at", "INTEGER", "记录时间", Unit: "utc_ms"),
                new("model", "TEXT", "模型"),
                new("input_tokens", "INTEGER", "报告的输入 token 数，包含缓存部分"),
                new("cache_read_tokens", "INTEGER", "从缓存读取的 token 数"),
                new("cache_write_tokens", "INTEGER", "写入缓存的 token 数"),
                new("output_tokens", "INTEGER", "输出 token 数"),
                new("reasoning_tokens", "INTEGER", "推理 token 数")], MinimalEnvelope: true),
        new("source_file", KindShape.State, true, "replay", "source_id",
            "对话记录文件的生命周期", "", [
                new("path", "TEXT", "观测到的源文件路径"),
                new("kind", "TEXT", "文件状态变化类型"),
                new("file_identity", "TEXT", "物理文件标识"),
                new("previous_offset", "INTEGER", "变化前最后提交的字节偏移量"),
                new("observed_length", "INTEGER", "观测到的文件长度（字节）")]),
    ]);
}
