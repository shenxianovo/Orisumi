using System.CommandLine;
using System.IO.Compression;
using System.Text.Json;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class PublishCommand
{
    internal static Command Create()
    {
        var viz = new Command("viz", "把当前提交的可视化站点换到线上。");
        viz.SetAction((_, token) => Viz(Repository.Require(), VizSite.Current(),
            Path.Combine(SystemLocations.Current.Commands, "orisumi"), RunProcess.Dotnet, Console.Out, token));
        return new Command("publish", "更新线上站点，不经过版本发布。") { viz };
    }

    internal static string[] VizArguments(string destination, string version) =>
        ["publish", "Host/Viz/Orisumi.Viz.csproj", "-c", "Release", "-r", "osx-arm64", "--self-contained",
            "-p:RuntimeFrameworkVersion=11.0.1", $"-p:InformationalVersion={version}",
            "-p:IncludeSourceRevisionInInformationalVersion=false", "-warnaserror", "-o", destination];

    // The site runs only on the Mac that builds it, so nothing is packaged or uploaded.
    private static async Task Viz(string checkout, VizSite site, string cli, string dotnet, TextWriter output, CancellationToken token)
    {
        site.Require();
        using var alone = new FileStream(site.Root + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await Git("fetch", "origin");
        var commit = (await Git("rev-parse", "HEAD")).Trim();
        if ((await Git("rev-list", "--count", $"refs/remotes/origin/main..{commit}")).Trim() is not "0" and var ahead)
            throw new InvalidDataException($"有 {ahead} 个提交还没推送到 origin/main。站点上的版本链接指向 GitHub，请先推送。");
        if ((await Git("status", "--porcelain", "--", DevCommand.VizDirectory, "Host/Viz")).Length > 0)
            output.WriteLine("工作区里没提交的 Viz 改动不会上线。");
        var version = $"{(await Git("show", "-s", "--format=%cs", commit)).Trim()}+{commit}";

        // Built from the commit in a directory of its own: others may be editing this checkout or serving it with Vite.
        var source = Directory.CreateTempSubdirectory("orisumi-viz-");
        try
        {
            var snapshot = Path.Combine(source.FullName, "source.zip");
            await Git("archive", "--format=zip", "-o", snapshot, commit, "--", "Directory.Build.props", "Host/Viz", DevCommand.VizDirectory);
            ZipFile.ExtractToDirectory(snapshot, source.FullName);
            await CheckCli(cli, Path.Combine(source.FullName, DevCommand.VizDirectory, "server", "commands.json"), token);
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

    // `dev viz` runs the CLI of the checkout, but the site runs the released one, which can be older.
    private static async Task CheckCli(string cli, string commands, CancellationToken token)
    {
        var missing = new List<string>();
        foreach (var (name, options) in JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllBytes(commands))!)
        {
            var path = name.Split('/');
            missing.AddRange(Missing(await Repository.Query(cli, Path.GetTempPath(), token, [.. path, "--help"]), string.Join(' ', path), options));
        }
        if (missing.Count > 0)
            throw new InvalidDataException($"正式版 CLI 还不支持：{string.Join("、", missing)}。请先发布并更新桌面版。");
    }

    // An unknown command prints the help of its parent, which does not name it. The site passes only a ref and a table
    // by position (Host/Viz/Queries.cs).
    internal static IEnumerable<string> Missing(string help, string command, string[] options) =>
        !help.Contains($"orisumi {command} ", StringComparison.Ordinal) ? [command]
            : options.Where(option => !help.Contains(option is "ref" or "table" ? $"orisumi {command} <{option}>" : $"--{option} ",
                StringComparison.Ordinal)).Select(option => $"{command} {option}");
}
