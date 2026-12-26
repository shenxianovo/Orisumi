using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

// The declaration this build writes for a source, or null for a source it does not know.
public static class DeclaredSchemas
{
    internal static IReadOnlyList<StreamSchema> All { get; } =
    [
        AndroidSchema.Schema, AntigravitySchema.Schema, BilibiliSchema.Schema, BrowserSchema.Schema, ChatGptSchema.Schema, ClaudeSchema.Schema, CodexSchema.Schema,
        DesktopSchema.For("macos"), DesktopSchema.For("windows"), StatementsSchema.Schema, SyncSchema.Schema, VRChatSchema.Schema,
        ValorantSchema.Schema, XSchema.Schema, XiaomiSchema.Schema
    ];

    public static StreamSchema? For(string category, string source) =>
        All.FirstOrDefault(s => s.Category == category && s.Source == source);
}
