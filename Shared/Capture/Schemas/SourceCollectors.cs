namespace Orisumi.Capture.Schemas;

// Sources written by a collector of another name. Their runs follow that collector, so status lists only the collector.
public static class SourceCollectors
{
    public static string Of(string source) =>
        source == ChatGptSchema.Schema.Source ? "codex" :
        source == XSchema.Schema.Source || source == BilibiliSchema.Schema.Source ? "browser" : source;
}
