namespace Orisumi.Core;

internal static partial class Platforms
{
    // Collectors that only build, install and start on one platform; every other collector runs on all of them.
    // Reading another device's data does not depend on this.
    private static readonly Dictionary<string, string> Bound = new(StringComparer.Ordinal)
    {
        ["android"] = "android",
        ["macos"] = "macos",
        ["windows"] = "windows",
        ["valorant"] = "windows",
        ["vrchat"] = "windows",
        ["xiaomi"] = "macos",
    };

    internal static string Current => Name(CurrentRid);

    internal static string Name(string rid) => rid switch
    {
        "osx-arm64" => "macos",
        "win-x64" => "windows",
        "linux-arm64" => "linux",
        "android-arm64" => "android",
        _ => throw new ArgumentException($"未知的目标 RID：{rid}。", nameof(rid)),
    };

    internal static bool Runs(string component, string rid) => Name(rid) switch
    {
        "linux" => component == "sync",
        "android" => component is "android" or "sync" or "host",
        var current => !Bound.TryGetValue(component, out var platform) || platform == current,
    };
}
