using System.CommandLine;
using Orisumi.Desktop;
using Orisumi.Core;
using static Orisumi.Dev.CheckCommand;

namespace Orisumi.Dev;

internal static class DevPlatform
{
    internal static IHostBuilder Host { get; } = new MacHostBuilder(HostBundle.Tools.Current);

    internal static void AddCommands(RootCommand root)
    {
        static ICollectorJobs Jobs(Instance instance) => new MacCollectorJobs(instance, SystemLocations.Current);
        root.Add(Deploy.Create(Platforms.CurrentRid, Jobs, Host));
        root.Add(ReleaseCommand.Create(Platforms.CurrentRid, Host));
        root.Add(PublishCommand.Create());
        root.Add(DevInstance.ResetCommand(Jobs));
    }

    internal static bool HasToolsPath(string tools) => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Any(entry => Path.TrimEndingDirectorySeparator(entry) == tools);

    internal static (string, string[]) Npm(string[] arguments) => ("npm", arguments);

    internal static async Task CheckPrerequisites(List<string> missing, CancellationToken token)
    {
        // Command Line Tools lack SwiftUI's macro plugins, so the GUI only builds with Xcode selected.
        var developer = await SetupCommand.Output("xcode-select", token, "-p");
        if (developer is null || !developer.Trim().EndsWith(".app/Contents/Developer", StringComparison.Ordinal))
            missing.Add($"Xcode：安装后运行 sudo xcode-select -s /Applications/Xcode.app（当前 {developer?.Trim() ?? "未安装"}）。");
    }

    internal static Check PlatformCheck { get; } = new("macOS app", [("swift", ["test", "--package-path", MacHostBuilder.AppPackage])]);

    internal static CheckCommand.Check[] NativeChecks() =>
    [
        Test("MacOSCaptureStartup"),
        Test("MacOSCaptureStatus"),
        Test("MacOSInstance", Repository.DevTests),
        Test("MacOSObservation"),
        Test("VizService", Repository.VizTests),
        Test("Map", Repository.VizTests),
        Test("Places", Repository.VizTests),
        Test("WindowsApp", Repository.WindowsAppTests),
        new("Viz", (context, _) => Task.FromResult<(string, string[])[]>([
            .. TypeCheck(context.Checkout, DevCommand.VizDirectory),
            (RunProcess.Dotnet, [.. PublishCommand.VizArguments(Path.Combine(context.Temporary, "viz"), "dev"),
                "--artifacts-path", Path.Combine(context.Temporary, "viz-build")]),
        ])),
        new("Docs", (context, _) => Task.FromResult(TypeCheck(context.Checkout, DevCommand.DocsDirectory).ToArray())),
    ];

    private static IEnumerable<(string, string[])> TypeCheck(string checkout, string directory)
    {
        if (!Directory.Exists(Path.Combine(checkout, directory, "node_modules")))
            yield return ("npm", ["--prefix", directory, "ci"]);
        yield return ("npm", ["--prefix", directory, "run", "types:check"]);
    }
}
