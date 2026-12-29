using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class StatementsSchema
{
    public static StreamSchema Schema { get; } = new("statements", "statements", [
        new("statement", ObservationKind.Sampled, IdentityScope.Global, true, "manual", "statement_key",
            "用户或 Agent 写下的声明，按用途标识，例如 rule/titles。at 为真实写入时间",
            "同一键跨设备取 (version, seq, stream_id) 最大的记录，持续有效至被更新或删除", [
                new("version", "INTEGER", "跨设备排序所用的逻辑版本"),
                new("kind", "TEXT", "声明类别，例如 title_rules、device_rules 或 note"),
                new("body_json", "TEXT", "以 JSON 保存的声明内容"),
                new("note", "TEXT", "用户或 Agent 可选填的理由", EmptyMeaning: "无")])
    ]);
}
