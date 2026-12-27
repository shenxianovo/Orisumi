using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class AntigravitySchema
{
    public static StreamSchema Schema { get; } = new("facts", "antigravity", [
        new("conversation", ObservationKind.Sampled, IdentityScope.Device, true, "poll", "conversation_id",
            "从本地数据库定期读取的对话摘要", "", [
                new("parent_conversation", "TEXT", "父对话 ID", EmptyMeaning: "根节点"),
                new("title", "TEXT", "标题", EmptyMeaning: "无标题"),
                new("preview", "TEXT", "预览文本", EmptyMeaning: "内容为空"),
                new("workspace_uris", "TEXT", "摘要中保存的工作区 URI"),
                new("agent_name", "TEXT", "Agent 名称", EmptyMeaning: "无"),
                new("nesting_depth", "INTEGER", "嵌套层数"),
                new("status", "TEXT", "状态"),
                new("step_count", "INTEGER", "步骤数"),
                new("last_modified_at", "INTEGER", "最后修改时间", Unit: "utc_ms"),
                new("last_user_input_at", "INTEGER", "最后一次用户输入时间", Unit: "utc_ms"),
                new("killed", "INTEGER", "对话是否被强制结束（0/1）")]),
        new("step", ObservationKind.Continuous, IdentityScope.Device, false, "replay", "<conversation_id>/<step_index>",
            "对话记录中的步骤及后续修订", "", [
                new("conversation", "TEXT", "对话 ID"),
                new("step_index", "INTEGER", "步骤序号"),
                new("source", "TEXT", "来源"),
                new("step_type", "TEXT", "步骤类型"),
                new("status", "TEXT", "状态"),
                new("created_at", "INTEGER", "创建时间", Unit: "utc_ms"),
                new("model", "TEXT", "模型"),
                new("input_tokens", "INTEGER", "来源报告的输入 token 数"),
                new("cache_read_tokens", "INTEGER", "从缓存读取的 token 数"),
                new("output_tokens", "INTEGER", "输出 token 数"),
                new("content", "TEXT", "从原始记录中提取的内容"),
                new("tool_calls_json", "TEXT", "按原始顺序排列的工具名", EmptyMeaning: "未调用工具"),
                new("error", "TEXT", "错误信息"),
                new("raw_zstd", "BLOB", "用 Zstandard 压缩的对话 JSON")]),
        new("source_file", ObservationKind.Continuous, IdentityScope.Device, true, "replay", "conversation_id",
            "对话记录文件的生命周期", "", [
                new("path", "TEXT", "观测到的源文件路径"),
                new("kind", "TEXT", "文件状态变化类型"),
                new("file_identity", "TEXT", "物理文件标识"),
                new("previous_offset", "INTEGER", "变化前最后提交的字节偏移量"),
                new("observed_length", "INTEGER", "观测到的文件长度（字节）")]),
    ]);
}
