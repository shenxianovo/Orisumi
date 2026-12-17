using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class BilibiliSchema
{
    public static StreamSchema Schema { get; } = new("facts", "bilibili", []);
}
