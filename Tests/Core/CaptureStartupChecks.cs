using Orisumi.Cli;
using Orisumi.Cli.Capture;
using Orisumi.Core;

internal static class CaptureStartupChecks
{
    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-startup-");
        try
        {
            var instance = Instance.Create(Path.Combine(temp.FullName, "store & spaces ' 引号"), "test_startup");
            var store = instance.Store;
            var host = Path.GetFullPath("Host/Cli/bin/Debug/net11.0");
            var programs = Platforms.Collectors(Platforms.CurrentRid);
            List<string> expected = ["antigravity", "browser", "claude", "codex", "sync", Platforms.Current];
            if (OperatingSystem.IsWindows()) expected.AddRange(["valorant", "vrchat"]);
            else expected.Add("xiaomi");
            Check(programs.Order().SequenceEqual(expected.Order()), "collector discovery");
            var jobs = new MemoryJobs();
            await CaptureStartup.Start(instance, jobs, TextWriter.Null, default, host);
            Check(jobs.Jobs["browser"].Spec!.Command.SequenceEqual(
                [RunProcess.Dotnet, Path.Combine(host, "orisumi.dll"), "--store", store.Root, "browser", "capture"]),
                "checkout starts with the managed host and no installed extension");
            var extension = ChromeExtension.DirectoryFor(instance);
            Directory.CreateDirectory(extension);
            File.WriteAllText(Path.Combine(extension, "manifest.json"), """{"name":"fixture"}""");
            ChromeExtension.Configure(extension, instance);

            if (OperatingSystem.IsMacOS())
            {
                await CaptureStartup.Start(instance, jobs, TextWriter.Null, default, host);
                Check(!jobs.Jobs.TryGetValue("xiaomi", out var optional) || optional.Spec is null, "unconfigured Xiaomi stays off");
                File.WriteAllText(store.XiaomiConfig, """{"from":"2026-12-18"}""");
            }
            await CaptureStartup.Start(instance, jobs, TextWriter.Null, default, host);
            foreach (var name in programs)
            {
                var job = jobs.Jobs[name].Spec!;
                Check(job.Command.SequenceEqual([RunProcess.Dotnet, Path.Combine(host, "orisumi.dll"), "--store", store.Root, name, "capture"]) &&
                    job.WorkingDirectory == store.Root && job.StandardOutput == Path.Combine(store.Logs, name + ".out.log") &&
                    job.StandardError == Path.Combine(store.Logs, name + ".err.log"), "job command and paths for " + name);
            }
            if (OperatingSystem.IsMacOS())
            {
                File.Delete(store.XiaomiConfig);
                await CaptureStartup.Start(instance, jobs, TextWriter.Null, default, host);
                Check(jobs.Jobs["xiaomi"].Spec is null && jobs.Jobs["macos"].Spec is not null,
                    "removing the local opt-in and restarting stops only Xiaomi");
            }
            await CaptureStartup.Stop(instance, jobs, TextWriter.Null, default);
            Check(jobs.Jobs.Values.All(job => job.Spec is null), "all collectors stopped");
        }
        finally { temp.Delete(true); }
    }
}
