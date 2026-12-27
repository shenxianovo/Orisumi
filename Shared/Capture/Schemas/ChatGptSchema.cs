using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class ChatGptSchema
{
    public static StreamSchema Schema { get; } = new("facts", "chatgpt", [
        new("conversation", ObservationKind.Sampled, IdentityScope.Global, true, "poll", "conversation_id",
            "桌面端本地目录和响应缓存中的云会话", "只有标题的会话也保留，缓存淘汰不表示删除", [
                new("title", "TEXT", "标题", EmptyMeaning: "无标题"),
                new("created_at", "INTEGER", "会话创建时间", Unit: "utc_ms"),
                new("updated_at", "INTEGER", "会话更新时间", Unit: "utc_ms"),
                new("origin", "TEXT", "会话来源", EmptyMeaning: "未指定"),
                new("archived", "INTEGER", "已归档（0/1）"),
                new("detail_at", "INTEGER", "最近一次读到当前分支末尾时的会话更新时间", Unit: "utc_ms"),
                new("current_node", "TEXT", "来源报告的当前节点"),
                new("current_message", "TEXT", "当前路径末尾的可见消息 ID，仅有历史页时先用该页末尾"),
                new("has_previous_page", "INTEGER", "最近详情页之前还有消息（0/1）"),
                new("has_next_page", "INTEGER", "最近详情页之后还有消息（0/1）")]),
        new("message", ObservationKind.Sampled, IdentityScope.Global, false, "poll", "<conversation_id>/<message_id>",
            "缓存里的对话消息及修订，保留树中的其他分支", "不含隐藏消息、思考和工具载荷", [
                new("conversation", "TEXT", "会话 ID"),
                new("parent_id", "TEXT", "原始父节点 ID", EmptyMeaning: "根节点"),
                new("previous_message", "TEXT", "沿树向上或按分页顺序找到的上一条可见消息 ID", EmptyMeaning: "已知起点"),
                new("role", "TEXT", "作者角色"),
                new("channel", "TEXT", "输出通道", EmptyMeaning: "未指定"),
                new("recipient", "TEXT", "接收方"),
                new("status", "TEXT", "消息状态"),
                new("created_at", "INTEGER", "消息创建时间", Unit: "utc_ms"),
                new("updated_at", "INTEGER", "消息更新时间", Unit: "utc_ms"),
                new("turn_id", "TEXT", "来源轮次 ID"),
                new("turn_exchange_id", "TEXT", "来源交换 ID"),
                new("working_turn_id", "TEXT", "来源工作轮次 ID"),
                new("automation_id", "TEXT", "定时任务 ID"),
                new("model", "TEXT", "模型标识"),
                new("has_versions", "INTEGER", "有其他版本（0/1）"),
                new("content", "TEXT", "按来源顺序排列的 parts JSON，含文字、语音转写和媒体引用"),
                new("raw_zstd", "BLOB", "Zstandard 压缩的消息 JSON，仅保留可见内容和选取的来源字段")]),
    ]);
}
