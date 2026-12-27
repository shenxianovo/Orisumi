using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class StatementsSchema
{
    public static StreamSchema Schema { get; } = new("statements", "statements", [
        new("statement", ObservationKind.Continuous, IdentityScope.Device, true, "manual", "statement_key",
            "用户或 Agent 写下的声明，按用途标识，例如 rule/titles", "", [
                new("kind", "TEXT", "声明类别，例如 title_rules、device_rules 或 note"),
                new("body_json", "TEXT", "以 JSON 保存的声明内容"),
                new("note", "TEXT", "用户或 Agent 可选填的理由", EmptyMeaning: "无")])
    ]);
}
