using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class StatementsSchema
{
    public static StreamSchema Schema { get; } = new("statements", "statements", [
        new("statement", KindShape.State, 1, true, "manual", "statement_key",
            "User or agent statement, keyed by purpose (e.g. rule/titles).", "", [
                new("kind", "TEXT", "Statement category, e.g. title_rules, device_merge, note."),
                new("body_json", "TEXT", "JSON payload of the statement."),
                new("note", "TEXT", "Optional human or agent rationale.", EmptyMeaning: "none")])
    ]);
}
