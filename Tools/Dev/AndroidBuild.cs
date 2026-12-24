using System.CommandLine;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class AndroidBuild
{
    private const string Project = "Host/Platforms/Android/Orisumi.App.Android.csproj";
    internal static readonly string[] Inputs =
    [
        ":(top,literal)Directory.Build.props", ":(top,literal)Collectors/Directory.Build.props", ":(top,literal)Assets/android.png",
        ":(top,literal)Shared/Core", ":(top,literal)Shared/Capture", ":(top,literal)Collectors/Android", ":(top,literal)Collectors/Sync",
        ":(top,literal)Host/Platforms/Android",
        ":(top,exclude,glob)**/Platforms/MacOS/**", ":(top,exclude,glob)**/Platforms/Windows/**",
        ":(top,exclude,glob)**/Tests/**", ":(top,exclude,glob)**/androidTest/**", ":(top,exclude,glob)**/test/**",
    ];

    internal static Command Create()
    {
        var release = new Option<bool>("--release") { Description = "打包正式版，需要正式签名密钥。默认打包开发版。" };
        var command = new Command("android", "打包 Android 应用，版本取 CHANGELOG.md 最新的版本节。") { release };
        command.SetAction(async (result, token) =>
        {
            var checkout = Repository.Require();
            var version = ReleaseChangelog.Resolve(ReleaseChangelog.Read(checkout), null).Version;
            Console.WriteLine(await Build(checkout, version, result.GetValue(release), token));
        });
        var requested = new Argument<string?>("version") { Arity = ArgumentArity.ZeroOrOne };
        var download = new Command("download", "下载指定版本或最新的 Android 正式 APK。") { requested };
        download.SetAction(async (result, token) =>
        {
            var checkout = Repository.Require();
            var version = result.GetValue(requested) is { } value ? ReleaseVersion.Require(value) :
                (await ReleasePlan.Latest(checkout, token)).GetValueOrDefault(ReleasePlan.Android)
                ?? throw new InvalidDataException("找不到 Android 正式发布。");
            var name = ReleaseVersion.AssetPrefix(version, ReleasePlan.Android) + ".apk";
            var directory = Path.Combine(checkout, "bin", "release");
            await Repository.Query("gh", checkout, token, ["release", "download", $"v{version}", "--pattern", name, "--dir", directory, "--clobber"]);
            Console.WriteLine(Path.Combine(directory, name));
        });
        command.Add(download);
        return command;
    }

    internal static async Task<string> Build(string checkout, Version version, bool release, CancellationToken token)
    {
        if (version.Minor > 99 || version.Build > 99) throw new InvalidDataException($"版本 {version} 无法换算成 Android 的 versionCode。");
        var identity = await Repository.WorkTree(checkout, token, Inputs);
        var full = $"{(release ? version : "dev")}+{identity}";
        var configuration = release ? "Release" : "Debug";
        var code = await Development.Run("dotnet", checkout, token, "build", Project, "-c", configuration, "-t:SignAndroidPackage",
            "-p:OrisumiPlatform=Android", $"-p:AndroidSdkDirectory={Tool("ANDROID_HOME")}", $"-p:JavaSdkDirectory={Tool("JAVA_HOME")}",
            $"-p:ApplicationDisplayVersion={version}", $"-p:ApplicationVersion={version.Major * 10000 + version.Minor * 100 + version.Build}",
            $"-p:InformationalVersion={full}", "-p:IncludeSourceRevisionInInformationalVersion=false");
        if (code != 0) throw new IOException($"Android 构建失败，退出码 {code}。");
        Console.WriteLine(full);
        return Path.Combine(checkout, "Host/Platforms/Android/bin", configuration, "net11.0-android/android-arm64",
            (release ? "dev.orisumi" : "dev.orisumi.dev") + "-Signed.apk");
    }

    private static string Tool(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } path && Directory.Exists(path)
        ? path : throw new ArgumentException($"{variable} 没有指向已安装的目录，见 Docs/content/docs/development/index.mdx。");
}
