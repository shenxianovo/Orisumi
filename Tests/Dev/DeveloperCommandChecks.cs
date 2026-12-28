using Orisumi.Core;
using Orisumi.Desktop;
using Orisumi.Dev;

internal sealed partial class InstanceChecks
{
    private async Task DeveloperCommands()
    {
        var jobs = new MemoryJobs();
        var store = Instance.Create(Under("reset dev"), "dev").Store;
        var prod = Instance.Create(Under("reset prod"), "prod").Store;
        Directory.CreateDirectory(prod.Logs);
        await ExpectAsync<ArgumentException>(() => DevInstance.Reset(prod.Root, _ => jobs, default), "prod");
        Check(Directory.Exists(prod.Logs), "reset leaves a prod store intact");

        var dev = (await Repository.Query(RunProcess.Dotnet, checkout, default,
            ["msbuild", Repository.DevProject, "-nologo", "-p:Configuration=Debug", "-getProperty:TargetPath"])).Trim();
        // A tiny checkout keeps this subprocess test isolated even if filtering regresses.
        var testCheckout = Directory.CreateDirectory(Under("check selection")).FullName;
        File.WriteAllText(Path.Combine(testCheckout, "Orisumi.slnx"), "<Solution />");
        Directory.CreateDirectory(Path.Combine(testCheckout, "Tools/Dev"));
        File.WriteAllText(Path.Combine(testCheckout, Repository.DevProject), "<Project />");
        Check((await InvokeDev("release", "build", "--out", "output")).Code == 2, "custom output requires a local build");
        Directory.CreateDirectory(Path.Combine(testCheckout, "Collectors"));
        var aot = await InvokeDev("check", "AOT", "--dev-store", prod.Root);
        Check(aot.Code == 1 && aot.Output.Contains("当前为 prod"), "check forwards the selected dev store to dev aot");
        var unknown = await InvokeDev("check", "WindowsPath", "pLaT");
        Check(unknown.Code == 2 && unknown.Output == "" && unknown.Error.Contains("pLaT") && unknown.Error.Contains("WindowsPath"),
            "unknown check names reject the whole request and list available checks");
        CheckCommand.Check[] sample = [new("Build", []),
            new("Platform", [(RunProcess.Dotnet, [dev, "check", "unknown"])]), CheckCommand.Test("WindowsPath")];
        var selected = CheckCommand.Select(sample, ["windowspath", "Platform", "WindowsPath"]);
        using var summary = new StringWriter();
        var code = await CheckCommand.Run(checkout, selected, summary, default);
        var lines = summary.ToString().TrimEnd().Split('\n');
        Check(code == 1 && lines[0].StartsWith("PASS Build (") && lines[1].StartsWith("FAIL Platform (") &&
            lines[^2].StartsWith("PASS WindowsPath (") && lines[^1].StartsWith("2/3 passed, failed: Platform ("),
            "checks run once in definition order regardless of case and summarize failures");

        var missing = await InvokeDev("capture", "status", "--store", store.Root);
        Check(missing.Code != 0 && missing.Error.Contains("orisumi-dev deploy"), "missing dev host gives deployment instructions");
        Directory.CreateDirectory(Path.GetDirectoryName(store.HostExecutable)!);
        File.WriteAllText(store.HostExecutable, "");
        string[] arguments = ["claude", "query", "--store", store.Root, "literal argument"];
        var forwardCode = await DevInstance.Forward(arguments, (executable, args, _, _) =>
        {
            Check(executable == store.HostExecutable && args.SequenceEqual(arguments), "forward discovers the installed host and preserves arguments");
            return Task.FromResult(23);
        });
        Check(forwardCode == 23, "forward preserves the host exit code");
        var refuse = await InvokeDev("capture", "stop", "--store", prod.Root);
        Check(refuse.Code != 0 && refuse.Error.Contains("prod"), "forwarding refuses a prod store override");

        foreach (var directory in new[] { store.FactsRoot, store.StatementsRoot, store.ReadingsRoot, store.ArchiveRoot, store.DerivedRoot, store.State, store.Logs })
            Directory.CreateDirectory(directory);
        await jobs.Set("browser", new JobSpec(["capture"], store.Root, "out", "err", "fixture"), default);
        var transient = Directory.CreateDirectory(Path.Combine(store.State, "capture")).FullName;
        Directory.CreateDirectory(store.Install);
        await DevInstance.Reset(store.Root, _ => jobs, default);
        Check(File.Exists(store.HostExecutable) && Instance.Open(store.Root).Name == "dev" && jobs.Jobs["browser"].Spec is null &&
            new[] { store.FactsRoot, store.ReadingsRoot, store.DerivedRoot, store.Logs }.All(directory => !Directory.Exists(directory)) &&
            !Directory.Exists(transient) && Directory.Exists(store.Install) && File.Exists(store.AppLock) &&
            Directory.Exists(store.StatementsRoot) && Directory.Exists(store.ArchiveRoot),
            "reset stops capture and clears observations/state/logs while preserving statements and archive");
        Console.WriteLine("PASS: check selection, forwarding to installed dev host, missing host guidance, prod refusal and dev reset");

        async Task<(int Code, string Output, string Error)> InvokeDev(params string[] args)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var code = await RunProcess.Run(RunProcess.Dotnet, [dev, .. args], stdout, default, directory: testCheckout, errors: stderr);
            return (code, stdout.ToString(), stderr.ToString());
        }
    }
}
