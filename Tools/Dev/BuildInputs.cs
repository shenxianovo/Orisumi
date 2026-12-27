using Orisumi.Core;

namespace Orisumi.Dev;

// Use the same Git pathspecs for dev identities, release planning and source archives.
internal static class BuildInputs
{
    private static readonly string[] MSBuildFiles = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"];
    private static readonly string[] Shared = [.. MSBuildFiles, "Shared/Core", "Shared/Capture"];
    private static readonly string[] Linux =
    [
        .. Shared,
        .. Exclude("MacOS", "Windows", "Android", "Desktop"),
    ];

    internal static readonly string[] Viz = [.. Linux, "Shared/Query", "Viz", ":(exclude)Viz/Sync"];
    internal static readonly string[] LinuxSync = [.. Linux, "Collectors/Directory.Build.props", "Collectors/Sync", "Viz/Sync"];

    private static readonly string[] Android =
    [
        .. Shared, "Shared/Query", "Collectors/Directory.Build.props", "Collectors/Android", "Collectors/Sync",
        "Host/Platforms/Android", "Host/Shell", "Assets/android.png",
        .. Exclude("MacOS", "Windows", "Linux", "Desktop"), ":(exclude,glob)**/androidTest/**",
    ];

    internal static string[] Paths(string rid) => rid switch
    {
        ReleasePlan.Android => Android,
        "linux-arm64" => LinuxSync,
        "osx-arm64" => Desktop(rid, "win-x64", "MacOS/MacHostBuilder.cs", "Windows"),
        "win-x64" => Desktop(rid, "osx-arm64", "Windows/WindowsHostBuilder.cs", "MacOS", "Unix"),
        _ => throw new ArgumentException($"未知的目标 RID：{rid}。", nameof(rid)),
    };

    private static string[] Desktop(string rid, string other, string builder, params string[] exclude) =>
    [
        .. MSBuildFiles, "Host", "Shared", "Collectors", "Tools/Dev/ExtensionBuild.cs", $"Tools/Dev/Platforms/{builder}",
        .. Exclude(["Android", "Linux", .. exclude]),
        ":(exclude)Collectors/Android",
        .. Platforms.Collectors(other).Except(Platforms.Collectors(rid)).Select(source => $":(exclude,icase)Collectors/{source}"),
        $":(exclude){DevCommand.ExtensionDirectory}/icons/{Platforms.Name(other)}-*.png",
    ];

    private static string[] Exclude(params string[] platforms) =>
    [
        ":(exclude,glob)**/Tests/**", ":(exclude,glob)**/test/**",
        .. platforms.Select(platform => $":(exclude,glob)**/Platforms/{platform}/**"),
    ];

    internal static Task<string> Identity(string checkout, string rid, CancellationToken token) =>
        Repository.WorkTree(checkout, token, Paths(rid)
            .Where(path => path.StartsWith(':') || Path.Exists(Path.Combine(checkout, path))).ToArray());
}
