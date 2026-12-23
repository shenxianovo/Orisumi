using System.CommandLine;

namespace Orisumi.Dev;

// The phone app carries the desktop version, so matching numbers mean both ends share the segment format and sync engine.
internal static class AndroidBuild
{
    private const string Project = "Host/Platforms/Android/Orisumi.App.Android.csproj";

    internal static Command Create()
    {
        var release = new Option<bool>("--release") { Description = "打包正式版，需要正式签名密钥。默认打包开发版。" };
        var command = new Command("android", "打包 Android 应用，版本取 CHANGELOG.md 最新的版本节。") { release };
        command.SetAction((result, token) => Run(Repository.Require(), result.GetValue(release), token));
        return command;
    }

    private static async Task<int> Run(string checkout, bool release, CancellationToken token)
    {
        var version = ReleaseChangelog.Resolve(ReleaseChangelog.Read(checkout), null).Version;
        if (version.Minor > 99 || version.Build > 99) throw new InvalidDataException($"版本 {version} 无法换算成 Android 的 versionCode。");
        var identity = await Repository.WorkTree(checkout, token,
        [
            ":(top,literal)Directory.Build.props", ":(top,literal)Collectors/Directory.Build.props", ":(top,literal)Assets/android.png",
            ":(top,literal)Shared/Core", ":(top,literal)Shared/Capture", ":(top,literal)Collectors/Android", ":(top,literal)Collectors/Sync",
            ":(top,literal)Host/Platforms/Android",
            ":(top,exclude,glob)**/Platforms/MacOS/**", ":(top,exclude,glob)**/Platforms/Windows/**"
        ]);
        var full = $"{(release ? version : "dev")}+{identity}";
        var configuration = release ? "Release" : "Debug";
        var code = await Development.Run("dotnet", checkout, token, "build", Project, "-c", configuration, "-t:SignAndroidPackage",
            "-p:OrisumiPlatform=Android", $"-p:AndroidSdkDirectory={Tool("ANDROID_HOME")}", $"-p:JavaSdkDirectory={Tool("JAVA_HOME")}",
            $"-p:ApplicationDisplayVersion={version}", $"-p:ApplicationVersion={version.Major * 10000 + version.Minor * 100 + version.Build}",
            $"-p:InformationalVersion={full}", "-p:IncludeSourceRevisionInInformationalVersion=false");
        if (code != 0) return code;
        Console.WriteLine($"{full}\n{Path.Combine(checkout, "Host/Platforms/Android/bin", configuration, "net11.0-android/android-arm64",
            (release ? "dev.orisumi" : "dev.orisumi.dev") + "-Signed.apk")}");
        return 0;
    }

    private static string Tool(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } path && Directory.Exists(path)
        ? path : throw new ArgumentException($"{variable} 没有指向已安装的目录，见 Docs/content/docs/development/index.mdx。");
}
