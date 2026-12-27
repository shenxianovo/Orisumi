using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using System.Xml.Linq;
using Orisumi.Core;
using Step = (string Executable, string[] Arguments);

namespace Orisumi.Dev;

internal static class CheckCommand
{
    internal sealed record Check(string Name, Func<Context, CancellationToken, Task<Step[]>> Steps, bool RequiresBuild = false)
    {
        internal Check(string name, Step[] steps, bool requiresBuild = false) : this(name, (_, _) => Task.FromResult(steps), requiresBuild) { }
    }

    private static Check[] Checks(string devRoot)
    {
        var dev = typeof(CheckCommand).Assembly.Location;
        return
        [
            new("Build", Build),
            .. !OperatingSystem.IsWindows() ? new[] { new Check("Windows compile", WindowsCompile) } : [],
            FileCheck("Platform"),
            FileCheck("WindowsPath"),
            FileCheck("CaptureStartup", requiresBuild: true),
            FileCheck("CaptureStatus"),
            FileCheck("Schema", requiresBuild: true),
            FileCheck("Segment"),
            FileCheck("CaptureIntegration"),
            FileCheck("BrowserIntegration"),
            new("DocsContent", (context, _) => Task.FromResult<Step[]>([
                context.RunFile("DocsContent"), Dotnet(dev, "dev", "docs", "schema", "--check")])),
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
            DevPlatform.PlatformCheck,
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

    private static Task<Step[]> Build(Context context, CancellationToken token)
    {
        var targets = DevPlatform.BuildTargets(context.Checkout);
        if (!OperatingSystem.IsWindows())
            return Task.FromResult<Step[]>([Dotnet("build", targets.Single(), "-warnaserror")]);

        // AndroidChecks runs on Windows too and references the Android collector project directly.
        string[] projects = [.. targets.Where(project => project != Repository.DevProject),
            "Collectors/Android/Orisumi.Collectors.Android.csproj"];
        return Task.FromResult<Step[]>([
            Dotnet("build", Repository.DevProject, "-warnaserror", "--artifacts-path", context.DevArtifacts),
            BuildProjects(context, "build.slnx", projects),
        ]);
    }

    private static Task<Step[]> WindowsCompile(Context context, CancellationToken token)
    {
        var path = Path.Combine(context.Temporary, "windows.proj");
        var project = new XElement("Project", new XAttribute("DefaultTargets", "Build"),
            new XElement("ItemGroup", Repository.ManagedProjects(context.Checkout, "win-x64").Select(file =>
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

    // A generated .slnx gives NuGet and MSBuild a standard restore and parallel build graph for the exact project set.
    private static Step BuildProjects(Context context, string name, IEnumerable<string> projects, params string[] options)
    {
        var path = Path.Combine(context.Temporary, name);
        var solution = new XElement("Solution", projects.Distinct(StringComparer.Ordinal).Select(file =>
            new XElement("Project", new XAttribute("Path", Path.GetFullPath(file, context.Checkout)))));
        solution.Save(path);
        return Dotnet(["build", path, "-warnaserror", "-tl:off", .. options]);
    }

    private static async Task<Step[]> SourceLauncherSteps(Context context, CancellationToken token)
    {
        var (checkout, temporary, _) = context;
        var packages = Path.Combine(temporary, "packages");
        var tools = Path.Combine(temporary, "tools");
        var launcher = Path.Combine(tools, OperatingSystem.IsWindows() ? "orisumi-dev.exe" : "orisumi-dev");
        var host = (await Repository.Query(RunProcess.Dotnet, checkout, token,
            ["msbuild", Repository.CliProject, "-nologo", "-p:Configuration=Debug", "-getProperty:TargetPath"])).Trim();
        return [Dotnet("pack", Repository.DevProject, "-c", "Release", "-o", packages, "--artifacts-path", Path.Combine(temporary, "pack")),
            Dotnet("tool", "install", "Orisumi.Dev", "--tool-path", tools, "--source", packages),
            context.RunFile("SourceLauncher", [launcher, Path.GetDirectoryName(host)!])];
    }

    private static async Task<int> Run(string checkout, Check[] checks, TextWriter output, CancellationToken token)
    {
        var total = Stopwatch.StartNew();
        var count = checks.Length;
        var temporary = Directory.CreateTempSubdirectory("orisumi-check-");
        var failed = new List<string>();
        using var references = new SemaphoreSlim(1);
        var context = new Context(checkout, temporary.FullName, Built: false);
        try
        {
            if (checks is [{ Name: "Build" } build, ..])
            {
                var result = await RunOne(build);
                Report(result);
                context = context with { Built = result.Error is null };
                checks = checks[1..];
            }

            using var slots = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
            var tasks = checks.Select(RunLimited).ToArray();
            foreach (var task in tasks)
                Report(await task);

            async Task<Result> RunLimited(Check check)
            {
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
                    // Without a successful Build, file-based checks still build their shared references;
                    // Browser extension's npm test also builds Build.cs against Shared/Capture directly.
                    var gate = (!context.Built && arguments is ["run", "--file", ..]) || check.Name == "Browser extension" ? references : null;
                    if (gate is not null) await gate.WaitAsync(token);
                    try
                    {
                        if (await RunProcess.Run(command.Executable, command.Arguments, capture, token, directory: checkout, errors: capture) == 0)
                            continue;
                    }
                    finally { gate?.Release(); }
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

    internal static Check FileCheck(string name, bool requiresBuild = false, bool referencesDev = false, string[]? arguments = null) =>
        new(name, (context, _) => Task.FromResult<Step[]>([context.RunFile(name, arguments, referencesDev)]), requiresBuild);

    internal sealed record Context(string Checkout, string Temporary, bool Built)
    {
        internal string DevArtifacts => Path.Combine(Temporary, "dev");

        internal Step RunFile(string name, string[]? arguments = null, bool referencesDev = false)
        {
            // Windows locks the running tool. Instance also needs Cli, which isn't in the isolated Dev build.
            var isolated = OperatingSystem.IsWindows() && referencesDev;
            var instance = isolated && name == "Instance";
            string[] artifacts = isolated ? ["--artifacts-path", instance ? Path.Combine(Temporary, "instance") : DevArtifacts] : [];
            string[] reuse = Built && !instance ? ["-p:BuildProjectReferences=false", "-p:RestoreRecursive=false"] : [];
            string[] forwarded = arguments is { Length: > 0 } ? ["--", .. arguments] : [];
            return Dotnet(["run", "--file", $"Tests/{name}Checks.cs", .. artifacts, .. reuse, .. forwarded]);
        }
    }
}
