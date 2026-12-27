using System.CommandLine;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class AndroidBuild
{
    internal enum Channel { Dev, Local, Release }

    private const string Project = "Host/Platforms/Android/Orisumi.App.Android.csproj";

    internal static Command Create()
    {
        var command = new Command("android", "打包 Android 开发版，版本取 CHANGELOG.md 最新的版本节。");
        command.SetAction(async (_, token) =>
        {
            var checkout = Repository.Require();
            var version = ReleaseChangelog.Resolve(ReleaseChangelog.Read(checkout), null).Version;
            Console.WriteLine(await Build(checkout, version, Channel.Dev, token));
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

    internal static (string Name, int Code) PackageVersion(Version version, Channel channel, string identity)
    {
        if (version.Minor > 99 || version.Build > 99) throw new InvalidDataException($"版本 {version} 无法换算成 Android 的 versionCode。");
        var name = channel switch
        {
            Channel.Dev => $"dev-{identity[..8]}",
            Channel.Local => $"{version}-local.{identity[..8]}",
            Channel.Release => version.ToString(),
            _ => throw new ArgumentOutOfRangeException(nameof(channel)),
        };
        return (name, checked(version.Major * 10000 + version.Minor * 100 + version.Build));
    }

    internal static async Task<string> Build(string checkout, Version version, Channel channel, CancellationToken token, string dotnet = "dotnet")
    {
        var identity = await BuildInputs.Identity(checkout, ReleasePlan.Android, token);
        var (display, versionCode) = PackageVersion(version, channel, identity);
        var release = channel != Channel.Dev;
        var configuration = release ? "Release" : "Debug";
        var code = await Development.Run(dotnet, checkout, token, "build", Project, "-c", configuration, "-t:SignAndroidPackage",
            "-p:OrisumiPlatform=Android", $"-p:AndroidSdkDirectory={Tool("ANDROID_HOME")}", $"-p:JavaSdkDirectory={Tool("JAVA_HOME")}",
            $"-p:ApplicationDisplayVersion={display}", $"-p:ApplicationVersion={versionCode}",
            $"-p:Version={version}", $"-p:OrisumiIdentity={identity}", "-p:IncludeSourceRevisionInInformationalVersion=false");
        if (code != 0) throw new IOException($"Android 构建失败，退出码 {code}。");
        Console.WriteLine(display);
        return Path.Combine(checkout, "Host/Platforms/Android/bin", configuration, "net11.0-android/android-arm64",
            (release ? "dev.orisumi" : "dev.orisumi.dev") + "-Signed.apk");
    }

    // An APK downloaded into bin/release has no local build provenance. Only reuse our own verified build.
    internal static string SaveRelease(string built, string package, string commit)
    {
        var digest = ReleaseManifest.HashFile(built);
        File.Copy(built, package, overwrite: true);
        File.WriteAllText(package + ".build", $"{commit} {digest} {Path.GetFileName(package)}");
        return CachedDigest(package, commit) ?? throw new InvalidDataException($"本地发布包校验失败：{package}");
    }

    internal static string? CachedDigest(string package, string commit)
    {
        if (!File.Exists(package) || !File.Exists(package + ".build")) return null;
        var digest = ReleaseManifest.HashFile(package);
        return File.ReadAllText(package + ".build") == $"{commit} {digest} {Path.GetFileName(package)}" ? digest : null;
    }

    private static string Tool(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } path && Directory.Exists(path)
        ? path : throw new ArgumentException($"{variable} 没有指向已安装的目录，见 Docs/content/docs/development/index.mdx。");
}
