namespace Orisumi.Capture.Schemas;

public static partial class DriftSchemas
{
    public static DriftPolicy.Declared Bilibili { get; } = new([], [], [],
        UnclassifiedPaths: ["endpoint", "request", "data", "item", "initial_state"]);
}
