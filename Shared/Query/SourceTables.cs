namespace Orisumi.Query;

internal static class SourceTables
{
    internal const string X = "x", Bilibili = "bilibili", ChatGpt = "chatgpt", Xiaomi = "xiaomi";

    // The scope of an object's key does not determine which device performed an action.
    internal static bool IsShared(string source) => source is X or Bilibili or ChatGpt or Xiaomi;

    internal static bool IsSiteAction(string source, string table) => (source, table) is (X or Bilibili, "action");
    internal static bool IsPlayback(string source, string table) => (source, table) is (Bilibili, "playback");

    internal static bool HasBehaviorDevice(string source, string table) =>
        !IsShared(source) || IsSiteAction(source, table) || IsPlayback(source, table);

    // SQL over one stored row. Request times order observations, never the events themselves.
    internal static string EventTime(string source, string table) => (source, table) switch
    {
        (X or Bilibili, "action") => "at",
        (Bilibili, "playback") or ("sync", "session") or (X or Bilibili, "sync") => "started_at",
        ("android", "usage" or "notification") => "occurred_at",
        ("android", "location") => "fixed_at",
        ("claude" or "codex", "usage") => "coalesce(recorded_at,at)",
        _ => "at"
    };

    // Tables covered by derived facts. Supplemental inputs (e.g. audio_session and turn)
    // retain their own counts and can still be requested explicitly.
    private static readonly string[] Desktop = ["system", "window", "focus", "process", "key_press", "mouse_press"];

    private static readonly Dictionary<string, string[]> Tables = new(StringComparer.Ordinal)
    {
        ["macos"] = Desktop,
        ["windows"] = Desktop,
        ["android"] = ["app", "system"],
        ["browser"] = ["visit", "page", "download", "bookmark", "tab", "window", "browser"],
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
