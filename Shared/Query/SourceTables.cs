namespace Orisumi.Query;

internal static class SourceTables
{
    internal const string X = "x", Bilibili = "bilibili", ChatGpt = "chatgpt", Xiaomi = "xiaomi";

    // The scope of an object's key does not determine which device performed an action.
    internal static bool IsShared(string source) => source is X or Bilibili or ChatGpt or Xiaomi;

    internal static bool HasBehaviorDevice(string source, string table) =>
        !IsShared(source) || (source, table) is (X or Bilibili, "action") or (Bilibili, "playback");

    // Tables covered by derived facts. Supplemental inputs (e.g. audio_session and turn)
    // retain their own counts and can still be requested explicitly.
    private static readonly string[] Desktop = ["system", "window", "focus", "process", "key_press", "mouse_press"];

    private static readonly Dictionary<string, string[]> Tables = new(StringComparer.Ordinal)
    {
        ["macos"] = Desktop,
        ["windows"] = Desktop,
        ["android"] = ["app", "system"],
        ["browser"] = ["visit", "page", "site_sync", "download", "bookmark", "tab", "window", "browser"],
        ["claude"] = ["event", "session"],
        [ChatGpt] = ["message", "conversation"],
        ["codex"] = ["item", "thread"],
        ["antigravity"] = ["step", "conversation"],
        ["vrchat"] = ["launch", "event"],
        ["valorant"] = ["event"],
        [Xiaomi] = ["sample"],
        [X] = ["tweet", "user", "engagement", "inbox_message", "folder_item",
            "post_reaction", "follow", "post_metrics", "account_metrics"],
        [Bilibili] = ["media", "part", "user", "history_item", "engagement", "folder_item", "follow", "comment", "inbox_message"]
    };

    internal static bool Interprets(string source, string table) =>
        Tables.TryGetValue(source, out var tables) && tables.Contains(table);

    internal static string[]? For(string source) => Tables.GetValueOrDefault(source);
}
