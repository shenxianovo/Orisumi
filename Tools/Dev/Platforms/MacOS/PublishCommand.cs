using System.CommandLine;
using System.IO.Compression;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class PublishCommand
{
    internal static readonly string[] VizInputs =
        ["Directory.Build.props", DevCommand.VizDirectory, "Shared/Core", "Shared/Capture", "Shared/Query"];

    internal static Command Create()
    {
        var viz = new Command("viz", "把当前提交的可视化站点换到线上。");
        viz.SetAction((_, token) => Viz(Repository.Require(), VizSite.Current(),
            RunProcess.Dotnet, Console.Out, token));
        return new Command("publish", "更新线上站点，不经过版本发布。") { viz };
    }

    internal static string[] VizArguments(string destination, string version) =>
        ["publish", "Viz/Server/Orisumi.Viz.csproj", "-c", "Release", "-r", "osx-arm64", "--self-contained",
            "-p:RuntimeFrameworkVersion=11.0.1", $"-p:InformationalVersion={version}",
            "-p:IncludeSourceRevisionInInformationalVersion=false", "-warnaserror", "-o", destination];

    // The site runs only on the Mac that builds it, so nothing is packaged or uploaded.
    private static async Task Viz(string checkout, VizSite site, string dotnet, TextWriter output, CancellationToken token)
    {
        site.Require();
        using var alone = new FileStream(site.Root + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await Git("fetch", "origin");
        var commit = (await Git("rev-parse", "HEAD")).Trim();
        if ((await Git("rev-list", "--count", $"refs/remotes/origin/main..{commit}")).Trim() is not "0" and var ahead)
            throw new InvalidDataException($"有 {ahead} 个提交还没推送到 origin/main。站点上的版本链接指向 GitHub，请先推送。");
        if ((await Git(["status", "--porcelain", "--", .. VizInputs])).Length > 0)
            output.WriteLine("工作区里没提交的 Viz 改动不会上线。");
        var version = $"{(await Git("show", "-s", "--format=%cs", commit)).Trim()}+{commit}";

        // Built from the commit in a directory of its own: others may be editing this checkout or serving it with Vite.
        var source = Directory.CreateTempSubdirectory("orisumi-viz-");
        try
        {
            var snapshot = Path.Combine(source.FullName, "source.zip");
            await Git(["archive", "--format=zip", "-o", snapshot, commit, "--", .. VizInputs]);
            ZipFile.ExtractToDirectory(snapshot, source.FullName);
            if (await Development.Run("npm", Path.Combine(source.FullName, DevCommand.VizDirectory), token, "ci") != 0)
                throw new IOException("Viz: npm ci 失败。");
            if (Directory.Exists(site.Staged)) Directory.Delete(site.Staged, recursive: true);
            output.Write(await Repository.Query(dotnet, source.FullName, token, VizArguments(site.Staged, version)));
            await site.Replace(site.Restart, site.Check, token);
            output.WriteLine($"站点已更新到 {version}。");
        }
        finally { source.Delete(recursive: true); }

        Task<string> Git(params string[] arguments) => Repository.Query("git", checkout, token, arguments);
    }
}
