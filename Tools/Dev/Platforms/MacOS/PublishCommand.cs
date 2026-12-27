using System.CommandLine;
using System.IO.Compression;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class PublishCommand
{
    internal static readonly string[] VizInputs =
        [.. Repository.MSBuildFiles, DevCommand.VizDirectory, "Shared/Core", "Shared/Capture", "Shared/Query"];

    internal static Command Create()
    {
        var viz = new Command("viz", "把当前提交的可视化站点换到线上。");
        viz.SetAction((_, token) => Viz(Repository.Require(), RunProcess.Dotnet, Console.Out, token));
        return new Command("publish", "更新线上站点，不经过版本发布。") { viz };
    }

    internal static string[] VizArguments(string destination, string version) =>
        ["publish", "Viz/Server/Orisumi.Viz.csproj", "-c", "Release", "-r", "linux-arm64", "--self-contained",
            "-p:RuntimeFrameworkVersion=11.0.1", $"-p:InformationalVersion={version}",
            "-p:IncludeSourceRevisionInInformationalVersion=false", "-warnaserror", "-o", destination];

    private static async Task Viz(string checkout, string dotnet, TextWriter output, CancellationToken token)
    {
        var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "orisumi-viz");
        var host = File.ReadAllText(Path.Combine(config, "host")).Trim();
        if (!ValidHost(host)) throw new InvalidDataException("请在 ~/.config/orisumi-viz/host 填写 SSH 主机别名。");
        using var alone = new FileStream(Path.Combine(config, "publish.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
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
            var stage = Path.Combine(source.FullName, "site");
            output.Write(await Repository.Query(dotnet, source.FullName, token, VizArguments(stage, version)));
            await Upload(stage, host, token);
            output.WriteLine($"站点已更新到 {version}。");
        }
        finally { source.Delete(recursive: true); }

        Task<string> Git(params string[] arguments) => Repository.Query("git", checkout, token, arguments);
    }

    internal static bool ValidHost(string host) => host.Length > 0 && char.IsAsciiLetterOrDigit(host[0]) &&
        host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    internal static async Task Upload(string stage, string host, CancellationToken token)
    {
        foreach (var file in new[] { "Orisumi.Viz", "Orisumi.Query.dll", "wwwroot/index.html" })
            if (!File.Exists(Path.Combine(stage, file))) throw new IOException($"站点构建缺少 {file}。");

        var id = Guid.NewGuid().ToString("N");
        var remote = "/opt/orisumi/.viz-" + id;
        try
        {
            await Repository.Query("rsync", stage, token, ["-rpt", "-e", "ssh -o BatchMode=yes",
                "--rsync-path=sudo -n rsync", "./", $"{host}:{remote}/"]);
        }
        catch
        {
            // Only an incomplete upload is safe to remove here. After activation it could hold the previous site.
            await RunProcess.Run("ssh", ["-o", "BatchMode=yes", host, "sudo", "-n", "rm", "-rf", "--", remote],
                null, CancellationToken.None);
            throw;
        }
        await Repository.Query("ssh", stage, token, ["-o", "BatchMode=yes", host,
            "sudo", "-n", "/usr/local/libexec/orisumi-publish", id]);
    }
}
