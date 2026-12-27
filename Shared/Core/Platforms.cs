namespace Orisumi.Core;

internal static partial class Platforms
{
    internal static string Current => Name(CurrentRid);

    internal static string Name(string rid) => rid switch
    {
        "osx-arm64" => "macos",
        "win-x64" => "windows",
        "linux-arm64" => "linux",
        "android-arm64" => "android",
        _ => throw new ArgumentException($"未知的目标 RID：{rid}。", nameof(rid)),
    };

    internal static string[] Collectors(string rid) => Name(rid) switch
    {
        "macos" => ["antigravity", "browser", "claude", "codex", "macos", "sync", "xiaomi"],
        "windows" => ["antigravity", "browser", "claude", "codex", "sync", "valorant", "vrchat", "windows"],
        "linux" => ["sync"],
        "android" => ["android", "sync"],
        _ => throw new ArgumentException($"未知的目标 RID：{rid}。", nameof(rid)),
    };
}
