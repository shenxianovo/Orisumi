using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using Orisumi.Core;
using Step = (string Executable, string[] Arguments);

namespace Orisumi.Dev;

internal static class CheckCommand
{
    internal sealed record Check(string Name, Func<string, string, CancellationToken, Task<Step[]>> Steps, bool RequiresBuild = false)
    {
        internal Check(string name, Step[] steps, bool requiresBuild = false) : this(name, (_, _, _) => Task.FromResult(steps), requiresBuild) { }
    }

    private static Check[] Checks(string devRoot)
    {
        var dev = typeof(CheckCommand).Assembly.Location;
        return
        [
            new("Build", (checkout, temporary, _) => Task.FromResult<Step[]>([.. DevPlatform.BuildTargets(checkout)
                .Select(project => Dotnet(["build", project, "-warnaserror", .. project == Repository.DevProject ? DevArtifacts(temporary) : []]))])),
            .. !OperatingSystem.IsWindows() ? new[] { new Check("Windows compile", WindowsCompile) } : [],
            FileCheck("Platform"),
            FileCheck("WindowsPath"),
            FileCheck("CaptureStartup", requiresBuild: true),
            FileCheck("CaptureStatus"),
            FileCheck("Schema", requiresBuild: true),
            FileCheck("Segment"),
            FileCheck("CaptureIntegration"),
            FileCheck("BrowserIntegration"),
            new("DocsContent", [RunFile("DocsContent"), Dotnet(dev, "dev", "docs", "schema", "--check")]),
            FileCheck("CaptureCoverage"),
            FileCheck("CaptureToday"),
            FileCheck("Shell"),
            FileCheck("CaptureDrift"),
            FileCheck("Query"),
            FileCheck("Day"),
            FileCheck("SiteQuery"),
            FileCheck("VRChatQuery"),
            FileCheck("Said"),
            FileCheck("Raw"),
            FileCheck("Rules"),
            FileCheck("Export"),
            FileCheck("Sync"),
            FileCheck("Android"),
            FileCheck("AntigravityIncremental"),
            FileCheck("ClaudeIncremental"),
            FileCheck("CodexIncremental"),
            FileCheck("Valorant"),
            FileCheck("VRChatIncremental"),
            .. OperatingSystem.IsMacOS() ? new[] { FileCheck("Xiaomi") } : [],
            FileCheck("Instance", referencesDev: true),
            DevPlatform.AlongsideInstance,
            FileCheck("OnCommand", referencesDev: true),
            FileCheck("Loc", referencesDev: true, arguments: [dev]),
            .. DevPlatform.NativeChecks(),
            new("AOT", [Dotnet(dev, "dev", "aot", "--dev-store", devRoot)]),
            new("SourceLauncher", SourceLauncherSteps),
            new("Browser extension", [("npm", ["--prefix", DevCommand.ExtensionDirectory, "ci"]),
                ("npm", ["--prefix", DevCommand.ExtensionDirectory, "test"])]),
        ];
    }

    internal static Command Create()
    {
        var store = DevInstance.StoreOption("--dev-store");
        var available = string.Join(", ", Checks("").Select(item => item.Name));
        var names = new Argument<string[]>("name")
        {
            Arity = ArgumentArity.ZeroOrMore,
            Description = $"可用检查项：{available}",
        };
        var check = new Command("check", "按名称运行开发验证，默认运行全部检查。") { names, store };
        check.SetAction((result, token) =>
        {
            var selected = Select(Checks(Path.GetFullPath(result.GetRequiredValue(store))), result.GetRequiredValue(names));
            return Run(Repository.Require(), selected, Console.Out, token);
        });
        return check;
    }

    internal static Check[] Select(Check[] checks, IEnumerable<string> requestedNames)
    {
        var available = string.Join(", ", checks.Select(item => item.Name));
        var requested = requestedNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = requested.Except(checks.Select(item => item.Name), requested.Comparer).ToArray();
        if (unknown.Length > 0)
            throw new ArgumentException($"未知检查项：{string.Join(", ", unknown)}。可用检查项：{available}");
        if (requested.Count == 0) return checks;
        var needsBuild = checks.Any(item => item.RequiresBuild && requested.Contains(item.Name));
        return checks.Where(item => requested.Contains(item.Name) || needsBuild && item.Name == "Build").ToArray();
    }

    private static Task<Step[]> WindowsCompile(string checkout, string temporary, CancellationToken token)
    {
        const string windows = "win-x64";
        return Task.FromResult<Step[]>([.. Repository.ManagedProjects(checkout, windows).Select(project =>
            Dotnet("build", project, "-c", "Release", "-r", windows, "-p:PublishAot=false", "-warnaserror", "-tl:off"))]);
    }

    private static async Task<Step[]> SourceLauncherSteps(string checkout, string temporary, CancellationToken token)
    {
        var packages = Path.Combine(temporary, "packages");
        var tools = Path.Combine(temporary, "tools");
        var launcher = Path.Combine(tools, OperatingSystem.IsWindows() ? "orisumi-dev.exe" : "orisumi-dev");
        var host = (await Repository.Query(RunProcess.Dotnet, checkout, token,
            ["msbuild", Repository.CliProject, "-nologo", "-p:Configuration=Debug", "-getProperty:TargetPath"])).Trim();
        return [Dotnet("pack", Repository.DevProject, "-c", "Release", "-o", packages),
            Dotnet("tool", "install", "Orisumi.Dev", "--tool-path", tools, "--source", packages),
            RunFile("SourceLauncher", [launcher, Path.GetDirectoryName(host)!])];
    }

    private static async Task<int> Run(string checkout, Check[] checks, TextWriter output, CancellationToken token)
    {
        var total = Stopwatch.StartNew();
        var temporary = Directory.CreateTempSubdirectory("orisumi-check-");
        var failed = new List<string>();
        try
        {
            foreach (var group in checks.GroupBy(check => check == DevPlatform.AlongsideInstance ? "Instance" : check.Name))
            {
                foreach (var (name, seconds, error) in await Task.WhenAll(group.Select(RunOne)))
                {
                    output.WriteLine(FormattableString.Invariant($"{(error is null ? "PASS" : "FAIL")} {name} ({seconds:F2}s)"));
                    if (error is null) continue;
                    failed.Add(name);
                    output.WriteLine(error);
                }
            }
        }
        finally { temporary.Delete(recursive: true); }
        var failures = failed.Count == 0 ? "" : $", failed: {string.Join(", ", failed)}";
        output.WriteLine(FormattableString.Invariant($"{checks.Length - failed.Count}/{checks.Length} passed{failures} ({total.Elapsed.TotalSeconds:F2}s)"));
        return failed.Count == 0 ? 0 : 1;

        async Task<(string Name, double Seconds, string? Error)> RunOne(Check check)
        {
            var elapsed = Stopwatch.StartNew();
            using var log = new StringWriter();
            var capture = TextWriter.Synchronized(log);
            try
            {
                foreach (var (executable, arguments) in await check.Steps(checkout, temporary.FullName, token))
                {
                    var command = Development.Command(executable, arguments);
                    if (await RunProcess.Run(command.Executable, command.Arguments, capture, token, directory: checkout, errors: capture) == 0)
                        continue;
                    token.ThrowIfCancellationRequested();
                    return (check.Name, elapsed.Elapsed.TotalSeconds, log.ToString().TrimEnd());
                }
                return (check.Name, elapsed.Elapsed.TotalSeconds, null);
            }
            catch (Exception error) when (error is Win32Exception or IOException)
            {
                capture.WriteLine(error.Message);
                return (check.Name, elapsed.Elapsed.TotalSeconds, log.ToString().TrimEnd());
            }
        }
    }

    private static Step Dotnet(params string[] arguments) => (RunProcess.Dotnet, arguments);

    internal static Check FileCheck(string name, bool requiresBuild = false, bool referencesDev = false, string[]? arguments = null) =>
        new(name, (_, temporary, _) => Task.FromResult<Step[]>([RunFile(name, arguments, referencesDev ? DevArtifacts(temporary) : [])]), requiresBuild);

    // After an AOT restore, rebuilding Orisumi.Dev overwrites DLLs held by check and release --verify on Windows.
    // Share a separate build tree between Build and the checks that reference the tool.
    private static string[] DevArtifacts(string temporary) => OperatingSystem.IsWindows()
        ? ["--artifacts-path", Path.Combine(temporary, "dev")] : [];

    private static Step RunFile(string name, string[]? arguments = null, string[]? options = null) =>
        Dotnet(arguments is { Length: > 0 } ? ["run", "--file", $"Tests/{name}Checks.cs", .. options ?? [], "--", .. arguments]
            : ["run", "--file", $"Tests/{name}Checks.cs", .. options ?? []]);
}
