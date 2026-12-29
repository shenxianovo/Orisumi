using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using System.Xml.Linq;
using Orisumi.Core;
using Step = (string Executable, string[] Arguments);

namespace Orisumi.Dev;

internal static class CheckCommand
{
    internal sealed record Check(string Name, Func<Context, CancellationToken, Task<Step[]>> Steps, string? TestProject = null)
    {
        internal IReadOnlyDictionary<string, string>? Environment { get; init; }

        internal Check(string name, Step[] steps, string? testProject = null) : this(name, (_, _) => Task.FromResult(steps), testProject) { }
    }

    private static Check[] Checks(string devRoot)
    {
        var dev = typeof(CheckCommand).Assembly.Location;
        return
        [
            new("Build", Build),
            .. !OperatingSystem.IsWindows() ? new[] { new Check("Windows compile", WindowsCompile) } : [],
            Test("Platform"),
            Test("WindowsPath"),
            Test("CaptureStartup"),
            Test("CaptureStatus"),
            Test("Schema"),
            Test("Segment"),
            Test("CaptureIntegration"),
            Test("BrowserIntegration"),
            new("DocsContent", (context, _) => Task.FromResult<Step[]>([
                context.RunTest(Repository.CoreTests, "DocsContent"), Dotnet(dev, "dev", "docs", "schema", "--check")]), Repository.CoreTests),
            Test("CaptureCoverage"),
            Test("CaptureToday"),
            Test("Shell"),
            Test("CaptureDrift"),
            Test("Query"),
            Test("Day"),
            Test("SiteQuery"),
            Test("VRChatQuery"),
            Test("Said"),
            Test("Raw"),
            Test("Rules"),
            Test("Export"),
            Test("Sync"),
            Test("Android"),
            Test("AntigravityIncremental"),
            Test("ClaudeIncremental"),
            Test("CodexIncremental"),
            Test("Valorant"),
            Test("VRChatIncremental"),
            .. OperatingSystem.IsMacOS() ? new[] { Test("Xiaomi") } : [],
            Test("Instance", Repository.DevTests),
            Test("MigrateV8", Repository.DevTests),
            DevPlatform.PlatformCheck,
            Test("OnCommand", Repository.DevTests),
            .. DevPlatform.NativeChecks(),
            new("AOT", [Dotnet(dev, "dev", "aot", "--dev-store", devRoot)]),
            new("SourceLauncher", SourceLauncherSteps, Repository.DevTests),
            new("Browser extension", [("npm", ["--prefix", DevCommand.ExtensionDirectory, "ci"]),
                ("npm", ["--prefix", DevCommand.ExtensionDirectory, "test"])])
            {
                Environment = new Dictionary<string, string> { ["ORISUMI_DEV_DLL"] = dev },
            },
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
        var needsBuild = checks.Any(item => item.TestProject is not null && requested.Contains(item.Name));
        return checks.Where(item => requested.Contains(item.Name) || needsBuild && item.Name == "Build").ToArray();
    }

    private static Task<Step[]> Build(Context context, CancellationToken token)
    {
        var builds = Repository.ManagedBuild(context.Checkout, context.Temporary, ["-warnaserror"], context.DevArtifacts);
        var tests = Checks("").Where(check => check.TestProject is not null).ToLookup(check => check.TestProject, check => check.Name);
        string[] projects = OperatingSystem.IsWindows()
            ? [Repository.CoreTests, Repository.DevTests, Repository.WindowsAppTests]
            : [Repository.CoreTests, Repository.DevTests, Repository.WindowsAppTests, Repository.VizTests];
        return Task.FromResult<Step[]>([.. builds.Select(Dotnet),
            .. projects.Select(project => context.RunTest(project, "--verify", [.. tests[project]]))]);
    }

    private static Task<Step[]> WindowsCompile(Context context, CancellationToken token)
    {
        var path = Path.Combine(context.Temporary, "windows.proj");
        var project = new XElement("Project", new XAttribute("DefaultTargets", "Build"),
            new XElement("ItemGroup", Repository.ManagedProjects("win-x64").Select(file =>
                new XElement("RestoreGraphProjectInputItems", new XAttribute("Include", Path.GetFullPath(file, context.Checkout))))),
            new XElement("Import", new XAttribute("Project", "$(MSBuildToolsPath)/NuGet.targets")),
            new XElement("Target", new XAttribute("Name", "Build"),
                new XElement("MSBuild", new XAttribute("Projects", "@(RestoreGraphProjectInputItems)"),
                    new XAttribute("Targets", "Build"), new XAttribute("BuildInParallel", "true"))));
        project.Save(path);
        return Task.FromResult<Step[]>([Dotnet("build", path, "-warnaserror", "-tl:off",
            "-p:Configuration=Release", "-p:RuntimeIdentifier=win-x64", "-p:PublishAot=false",
            "--artifacts-path", Path.Combine(context.Temporary, "windows"))]);
    }

    private static async Task<Step[]> SourceLauncherSteps(Context context, CancellationToken token)
    {
        var (checkout, temporary) = context;
        var packages = Path.Combine(temporary, "packages");
        var tools = Path.Combine(temporary, "tools");
        var launcher = Path.Combine(tools, OperatingSystem.IsWindows() ? "orisumi-dev.exe" : "orisumi-dev");
        var host = (await Repository.Query(RunProcess.Dotnet, checkout, token,
            ["msbuild", Repository.CliProject, "-nologo", "-p:Configuration=Debug", "-getProperty:TargetPath"])).Trim();
        return [Dotnet("pack", Repository.DevProject, "-c", "Release", "-o", packages, "--artifacts-path", Path.Combine(temporary, "pack")),
            Dotnet("tool", "install", "Orisumi.Dev", "--tool-path", tools, "--source", packages),
            context.RunTest(Repository.DevTests, "SourceLauncher", launcher, Path.GetDirectoryName(host)!)];
    }

    internal static async Task<int> Run(string checkout, Check[] checks, TextWriter output, CancellationToken token)
    {
        var total = Stopwatch.StartNew();
        var count = checks.Length;
        var temporary = Directory.CreateTempSubdirectory("orisumi-check-");
        var failed = new List<string>();
        var built = false;
        var context = new Context(checkout, temporary.FullName);
        try
        {
            if (checks is [{ Name: "Build" } build, ..])
            {
                var result = await RunOne(build);
                Report(result);
                built = result.Error is null;
                checks = checks[1..];
            }

            using var slots = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
            var tasks = checks.Select(RunLimited).ToArray();
            foreach (var task in tasks)
                Report(await task);

            async Task<Result> RunLimited(Check check)
            {
                if (!built && check.TestProject is not null) return new(check.Name, 0, "Build 失败，未运行此检查。");
                await slots.WaitAsync(token);
                try { return await RunOne(check); }
                finally { slots.Release(); }
            }
        }
        finally { temporary.Delete(recursive: true); }
        var failures = failed.Count == 0 ? "" : $", failed: {string.Join(", ", failed)}";
        output.WriteLine(FormattableString.Invariant($"{count - failed.Count}/{count} passed{failures} ({total.Elapsed.TotalSeconds:F2}s)"));
        return failed.Count == 0 ? 0 : 1;

        void Report(Result result)
        {
            var (name, seconds, error) = result;
            output.WriteLine(FormattableString.Invariant($"{(error is null ? "PASS" : "FAIL")} {name} ({seconds:F2}s)"));
            if (error is null) return;
            failed.Add(name);
            output.WriteLine(error);
        }

        async Task<Result> RunOne(Check check)
        {
            var elapsed = Stopwatch.StartNew();
            using var log = new StringWriter();
            var capture = TextWriter.Synchronized(log);
            try
            {
                foreach (var (executable, arguments) in await check.Steps(context, token))
                {
                    var command = Development.Command(executable, arguments);
                    if (await RunProcess.Run(command.Executable, command.Arguments, capture, token, directory: checkout,
                        errors: capture, environment: check.Environment) == 0)
                        continue;
                    token.ThrowIfCancellationRequested();
                    return new(check.Name, elapsed.Elapsed.TotalSeconds, log.ToString().TrimEnd());
                }
                return new(check.Name, elapsed.Elapsed.TotalSeconds, null);
            }
            catch (Exception error) when (error is Win32Exception or IOException)
            {
                capture.WriteLine(error.Message);
                return new(check.Name, elapsed.Elapsed.TotalSeconds, log.ToString().TrimEnd());
            }
        }
    }

    private static Step Dotnet(params string[] arguments) => (RunProcess.Dotnet, arguments);

    private sealed record Result(string Name, double Seconds, string? Error);

    internal static Check Test(string name, string project = Repository.CoreTests) =>
        new(name, (context, _) => Task.FromResult<Step[]>([context.RunTest(project, name)]), project);

    internal sealed record Context(string Checkout, string Temporary)
    {
        internal string DevArtifacts => Path.Combine(Temporary, "dev");

        internal Step RunTest(string project, string name, params string[] arguments)
        {
            var assembly = Path.GetFileNameWithoutExtension(project);
            var output = OperatingSystem.IsWindows() && project == Repository.DevTests
                ? Path.Combine(DevArtifacts, "bin", assembly, "debug")
                : Path.Combine(Path.GetDirectoryName(project)!, "bin", "Debug", "net11.0");
            return Dotnet([Path.Combine(output, assembly + ".dll"), name, .. arguments]);
        }
    }
}
