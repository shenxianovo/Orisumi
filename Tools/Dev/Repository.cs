using System.Xml.Linq;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class Repository
{
    internal const string DevProject = "Tools/Dev/Orisumi.Dev.csproj";
    internal const string SupervisorProject = "Host/Platforms/Windows/Supervisor/Orisumi.Supervisor.Windows.csproj";
    internal const string AppProject = "Host/Platforms/Windows/App/Orisumi.App.Windows.csproj";
    internal const string CliProject = "Host/Cli/Orisumi.Cli.csproj";

    internal const string CoreTests = "Tests/Core/Orisumi.Tests.csproj";
    internal const string DevTests = "Tests/Dev/Orisumi.Tests.Dev.csproj";
    internal const string VizTests = "Tests/Viz/Orisumi.Tests.Viz.csproj";
    internal const string WindowsAppTests = "Tests/WindowsApp/Orisumi.Tests.WindowsApp.csproj";

    internal static string[] HostProjects(string rid) =>
        Platforms.Name(rid) == "windows" ? [CliProject, SupervisorProject, AppProject] : [CliProject];

    internal static IEnumerable<string> ManagedProjects(string rid) =>
        [DevProject, .. HostProjects(rid)];

    internal static string[][] ManagedBuild(string checkout, string temporary, string[] options, string? devArtifacts = null)
    {
        if (!OperatingSystem.IsWindows()) return [["build", "Orisumi.slnx", .. options]];

        // Windows locks the running tool. Checks build it separately for tests that reference Dev.
        string[] projects = devArtifacts is null ? [.. ManagedProjects(Platforms.CurrentRid)] :
            [.. HostProjects(Platforms.CurrentRid), CoreTests, WindowsAppTests];
        var path = Path.Combine(temporary, "build.slnx");
        new XElement("Solution", projects.Select(file =>
            new XElement("Project", new XAttribute("Path", Path.GetFullPath(file, checkout))))).Save(path);
        string[] build = ["build", path, "-tl:off", .. options];
        return devArtifacts is null ? [build] : [["build", DevTests, "--artifacts-path", devArtifacts, .. options], build];
    }

    internal static string? Find(string start)
    {
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Orisumi.slnx")) &&
                File.Exists(Path.Combine(directory.FullName, DevProject)))
                return directory.FullName;
            // A nested, unrelated checkout owns its own commands.
            if (Path.Exists(Path.Combine(directory.FullName, ".git")))
                break;
        }
        return null;
    }

    internal static string Require() => Find(Environment.CurrentDirectory) ??
        throw new DirectoryNotFoundException("请在 Orisumi 仓库或其子目录中运行 orisumi-dev。");

    internal static async Task<string> WorkTree(string checkout, CancellationToken token, string[]? pathspecs = null)
    {
        var temporary = Directory.CreateTempSubdirectory("orisumi-index-");
        try
        {
            var path = Path.Combine(temporary.FullName, "index");
            // A whole-checkout snapshot must retain tracked files that also match ignore rules.
            // Target snapshots start empty so nothing outside their pathspecs enters the tree.
            if (pathspecs is null)
            {
                var index = await Query("git", checkout, token, ["rev-parse", "--git-path", "index"]);
                var source = Path.GetFullPath(index.TrimEnd(), checkout);
                if (File.Exists(source)) File.Copy(source, path);
            }
            var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = path };
            await Query("git", checkout, token, ["add", "-A", "--", .. pathspecs ?? []], environment);
            return (await Query("git", checkout, token, ["write-tree"], environment)).Trim();
        }
        finally { temporary.Delete(recursive: true); }
    }

    internal static async Task<string> Query(string executable, string directory, CancellationToken token, string[] arguments,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var code = await RunProcess.Run(executable, arguments, output, token, directory: directory, errors: errors, environment: environment);
        token.ThrowIfCancellationRequested();
        if (code != 0) throw new IOException($"{executable} {string.Join(' ', arguments)} 退出码 {code}：{errors.ToString().Trim()}");
        return output.ToString();
    }
}
