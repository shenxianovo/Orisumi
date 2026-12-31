using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Cli.Capture;
using Orisumi.Core;
using Orisumi.Desktop;
using Orisumi.Dev;

internal sealed partial class InstanceChecks
{
    private void TaskDefinition()
    {
        const string root = @"C:\Users\A & B\Orisumi-dev";
        const string user = "S-1-5-21-100";
        var supervisor = root + @"\app\host\orisumi-supervisor.exe";
        var app = root + @"\app\host\orisumi-app.exe";
        Verify(WindowsTaskDefinition.Capture(user, supervisor, root), supervisor, capture: true);
        Verify(WindowsTaskDefinition.App(user, app), app, capture: false);

        void Verify(XDocument xml, string command, bool capture)
        {
            var task = XDocument.Parse(xml.ToString()).Root!;
            var ns = task.Name.Namespace;
            string? Value(params string[] names) => names.Aggregate((XElement?)task, (node, name) => node?.Element(ns + name))?.Value;
            Check(ns.NamespaceName == "http://schemas.microsoft.com/windows/2004/02/mit/task" &&
                Value("Triggers", "LogonTrigger", "UserId") == user && Value("Principals", "Principal", "UserId") == user &&
                Value("Principals", "Principal", "LogonType") == "InteractiveToken" &&
                Value("Principals", "Principal", "RunLevel") == (capture ? "HighestAvailable" : "LeastPrivilege"),
                "interactive logon for the specified user; only capture runs elevated");
            Check(Value("Settings", "MultipleInstancesPolicy") == "IgnoreNew" && Value("Settings", "ExecutionTimeLimit") == "PT0S" &&
                Value("Settings", "DisallowStartIfOnBatteries") == "false" && Value("Settings", "StopIfGoingOnBatteries") == "false",
                "unlimited runtime on AC and battery");
            Check(capture ? Value("Settings", "RestartOnFailure", "Interval") == "PT1M" && Value("Settings", "RestartOnFailure", "Count") == "999"
                : Value("Settings", "RestartOnFailure") is null, "only capture restarts on failure");
            Check(Value("Actions", "Exec", "Command") == command && Value("Actions", "Exec", "Arguments") == (capture ? $"--store \"{root}\"" : null),
                "task action preserves paths and passes --store only to capture");
        }
    }

    private async Task AppLogin()
    {
        foreach (var previous in new ScheduledTaskState?[] { null, new("old", false), new("old", true) })
        {
            var task = new FixtureAppTask(previous);
            var login = new WindowsLoginRegistration(task, default);
            await login.Apply(default);
            Check(task.State == new ScheduledTaskState("new", true) && task.Starts == (previous?.Active == true ? 0 : 1),
                "login registers the new task and starts only an idle app");
            await login.Restore(default);
            Check(task.State == previous && task.Stops == (previous?.Active == true ? 0 : 1),
                "rollback restores the previous definition and running state");
        }
    }

    private async Task RollbackChangedCollectors()
    {
        var instance = Instance.Create(Under("transaction store"), "test_rollback");
        var platform = new FixtureInstallation();
        var jobs = new MemoryJobs();
        var first = Package("transaction old", instance, null, 'a');
        await InstallCommand.Run(instance, first, jobs, platform, TextWriter.Null, default);
        foreach (var source in new[] { "claude", "codex" })
            await jobs.Set(source, JobSpec.For(instance.Store, source, new string('a', 40)), default);

        var previousManifest = File.ReadAllText(instance.Store.Manifest);
        var previousJobs = jobs.Jobs.ToDictionary();
        var previousPayloads = ReleaseManifest.HashFiles(instance.Store.App);
        var upgrade = Package("transaction update", instance, null, 'c');
        jobs.Changes.Clear();
        platform.FailActivation = instance.Store.BrowserExtension;
        await ExpectAsync<IOException>(() => InstallCommand.Run(instance, upgrade, jobs, platform, TextWriter.Null, default), "activation");
        Check(File.ReadAllText(instance.Store.Manifest) == previousManifest && jobs.Changes.Count == 0 &&
            ReleaseManifest.HashFiles(instance.Store.App).SequenceEqual(previousPayloads) &&
            !Directory.EnumerateDirectories(instance.Store.Install, "staging-*").Any(),
            "a failure activating the extension restores the host and removes staging before any job changes");
        platform.FailActivation = null;
        jobs.Fail = "codex";
        await ExpectAsync<IOException>(() => InstallCommand.Run(instance, upgrade, jobs, platform, TextWriter.Null, default), "injected failure: codex");
        Check(jobs.Changes.SequenceEqual(["set claude", "set codex", "restore codex", "restore claude"]),
            $"failure after changing the second registration restores both in reverse order (actual: [{string.Join(", ", jobs.Changes)}])");
        Check(File.ReadAllText(instance.Store.Manifest) == previousManifest &&
            previousJobs.All(item => jobs.Jobs[item.Key] == item.Value) &&
            ReleaseManifest.HashFiles(instance.Store.App).SequenceEqual(previousPayloads),
            "the previous manifest, payloads and job specifications agree after rollback");
        Console.WriteLine("PASS: second collector failure restores both registrations and both installed payloads");
    }

    private async Task Install()
    {
        var instance = Instance.Create(Under("whole package install"), "dev");
#if Windows
        var windows = new WindowsInstallation(instance);
        var host = Directory.CreateDirectory(Under("windows host")).FullName;
        Task Verify(bool current) => windows.VerifyHost(host, requireReleaseCertificate: !current, requireCurrentLayout: current, default);
        await ExpectAsync<FileNotFoundException>(() => Verify(false), "orisumi.exe");
        File.WriteAllText(windows.HostExecutable(host), "");
        await Verify(false);
        await ExpectAsync<FileNotFoundException>(() => Verify(true), WindowsInstallation.SupervisorExecutable);
        File.WriteAllText(Path.Combine(host, WindowsInstallation.SupervisorExecutable), "");
        await ExpectAsync<FileNotFoundException>(() => Verify(true), WindowsInstallation.AppExecutable);
        File.WriteAllText(Path.Combine(host, WindowsInstallation.AppExecutable), "");
        await Verify(true);
#endif
        var jobs = new MemoryJobs();
        var platform = new FixtureInstallation();
        Task Apply(string package) => InstallCommand.Run(instance, package, jobs, platform, TextWriter.Null, default);
        var first = Package("initial", instance, null, 'a');
        using var unpacked = new StringWriter();
        var standalone = Store.HostExecutableIn(Path.Combine(first, "host"));
        var binaries = Path.GetDirectoryName(standalone)!;
        var original = Path.Combine(binaries, "shared");
        File.WriteAllText(original, "original");
        File.CreateHardLink(Path.Combine(binaries, "launcher"), original);
        var firstManifest = ReleaseManifest.Read(Path.Combine(first, ReleaseManifest.FileName));
        (firstManifest with { Files = ReleaseManifest.HashFiles(first) }).Write(Path.Combine(first, ReleaseManifest.FileName));
        Check(await Commands.Create(unpacked, Path.GetDirectoryName(standalone)).Parse(["--version"]).InvokeAsync() == 0 &&
            unpacked.ToString().Trim() == "dev · 01234567*", "an unpacked host reports the package manifest");
        string segment;
        using (var writer = new SegmentStreamWriter(instance.Store.Root, BrowserSchema.Schema, "fixture"))
            segment = writer.CurrentPath;
        void ChangeContract(int version)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = segment, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE _segment SET contract_version=$version";
            cmd.Parameters.AddWithValue("$version", version);
            cmd.ExecuteNonQuery();
        }
        ChangeContract(SegmentContract.Version + 1);
        await ExpectAsync<MigrationRequiredException>(() => Apply(first), "迁移");
        Check(!File.Exists(instance.Store.Manifest) && jobs.Changes.Count == 0, "migration guard precedes installation");
        ChangeContract(SegmentContract.Version);
        await Apply(first);
        Check(platform.HostVerification is { ReleaseCertificate: false, CurrentLayout: true }, "install requires the current host layout");
        Check(jobs.Changes.Count == 0, "first install leaves capture stopped");
        var installedBinaries = Path.GetDirectoryName(instance.Store.HostExecutable)!;
        File.WriteAllText(Path.Combine(installedBinaries, "launcher"), "changed");
        Check(File.ReadAllText(Path.Combine(installedBinaries, "shared")) == "changed" && File.ReadAllText(original) == "original",
            "install preserves hard links within the staged copy without linking back to the source");
        var extension = ChromeExtension.DirectoryFor(instance);
        ChromeExtension.CheckConfiguration(extension, instance);
        Check(File.ReadAllText(Path.Combine(extension, "manifest.json")).Contains("\"Orisumi Dev\"") &&
            !File.Exists(Path.Combine(first, "collectors/browser/extension/config.json")), "install configures only the staged extension");
        await CaptureStartup.Start(instance, jobs, TextWriter.Null, default);
        await jobs.Set("codex", null, default);
        jobs.Changes.Clear();
        await Apply(Package("changed", instance, null, 'd'));
        var active = Platforms.Collectors(Platforms.CurrentRid).Where(instance.Store.CollectorEnabled).Except(["codex"]);
        Check(jobs.Changes.Order().SequenceEqual(active.Select(name => "set " + name).Order()) &&
            active.All(name => jobs.Jobs[name].Spec is { } spec && spec.Identity == new string('d', 40) &&
                spec.Command.SequenceEqual([instance.Store.HostExecutable, "--store", instance.Store.Root, name, "capture"])) &&
            jobs.Jobs["codex"].Spec is null, "all active jobs restart with the installed host and stopped jobs stay off");
        jobs.Changes.Clear();
        var previous = File.ReadAllText(instance.Store.Manifest);
        var invalid = Package("invalid release", instance, null, '1');
        var path = Path.Combine(invalid, ReleaseManifest.FileName);
        var manifest = ReleaseManifest.Read(path);
        (manifest with { Identity = new string('2', 40) }).Write(path);
        await ExpectAsync<InvalidDataException>(() => Apply(invalid), "describe");
        (manifest with { Files = manifest.Files.Where(pair => pair.Key.StartsWith("host/")).ToDictionary() }).Write(path);
        await ExpectAsync<InvalidDataException>(() => Apply(invalid), "Chrome 扩展");
        (manifest with { Files = new(manifest.Files) { ["additional/file"] = new string('0', 64) } }).Write(path);
        await ExpectAsync<InvalidDataException>(() => Apply(invalid), "无效的发布文件路径");
        (manifest with { Channel = "local" }).Write(path);
        await ExpectAsync<InvalidDataException>(() => Apply(invalid), "版本");
        (manifest with { Platform = "other" }).Write(path);
        await ExpectAsync<InvalidDataException>(() => Apply(invalid), "发布平台");
        (manifest with { Instance = "prod" }).Write(path);
        await ExpectAsync<InvalidDataException>(() => Apply(invalid), "目标实例");
        manifest.Write(path);
        var extra = Path.Combine(ReleaseManifest.ExtensionDirectory(invalid), "extra.js");
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(extra, path);
            await ExpectAsync<InvalidDataException>(() => Apply(invalid), "符号链接");
            File.Delete(extra);
        }
        File.WriteAllText(extra, "unlisted");
        await ExpectAsync<InvalidDataException>(() => Apply(invalid), "SHA-256");
        File.Delete(extra);
        File.AppendAllText(Store.HostExecutableIn(Path.Combine(invalid, "host")), "tampered");
        await ExpectAsync<InvalidDataException>(() => Apply(invalid), "SHA-256");
        File.WriteAllText(path, "{}");
        await ExpectAsync<JsonException>(() => Apply(invalid));
        Check(File.ReadAllText(instance.Store.Manifest) == previous && jobs.Changes.Count == 0,
            "invalid releases preserve the manifest and registrations");
        using var status = new StringWriter();
        await CaptureStatus.Write(instance, jobs, false, status, default);
        Check(status.ToString().Contains("dev · 01234567*") && !status.ToString().Contains(new string('a', 40)),
            "text status shows the dev checkout, not package identifiers");
        ChangeContract(SegmentContract.Version + 1);
        await ExpectAsync<MigrationRequiredException>(() => CaptureStartup.Start(instance, jobs, output: TextWriter.Null, default), "迁移");
        Check(jobs.Changes.Count == 0, "migration guard preserves active registrations");
        ChangeContract(SegmentContract.Version);
        if (OperatingSystem.IsMacOS())
        {
            await Apply(Package("optional", instance, null, '1'));
            using var optional = new StringWriter();
            await CaptureStatus.Write(instance, jobs, true, optional, default);
            Check(!jobs.Changes.Contains("set xiaomi") && !optional.ToString().Contains("\"xiaomi\""),
                "an unconfigured optional collector stays off and out of status on install");
            File.WriteAllText(instance.Store.XiaomiConfig, """{"from":"2026-12-18"}""");
            await CaptureStartup.Start(instance, jobs, TextWriter.Null, default);
            Check(jobs.Jobs["xiaomi"].Supervised, "configured collector is running");
            File.Delete(instance.Store.XiaomiConfig);
            await Apply(Package("disabled", instance, null, '2'));
            Check(!jobs.Jobs["xiaomi"].Supervised && jobs.Jobs["browser"].Supervised,
                "update removes a disabled registration without stopping other collectors");
        }
        await CaptureStartup.Stop(instance, jobs, TextWriter.Null, default);
        Check(jobs.Jobs.Values.All(job => !job.Supervised), "stop removes every active job");
    }

    private async Task Deployment(string source)
    {
        var fixture = Directory.CreateDirectory(Under("deploy tools")).FullName;
        var jobs = new MemoryJobs();
        var platform = new FixtureInstallation();
        var root = Under("dev store '中文");
        var dotnet = FixtureProgram.Tool(fixture, "publish-fixture");
        FixtureProgram.Tool(fixture, "node");
        FixtureProgram.Tool(fixture, "npm");
        var path = Environment.GetEnvironmentVariable("PATH");
        using var output = new StringWriter();
        var host = new FixtureHost(RunHost);
        string[][] Published() => Directory.GetFiles(fixture, "published-*").Select(File.ReadAllLines).ToArray();
        try
        {
            Environment.SetEnvironmentVariable("PATH", fixture + Path.PathSeparator + path);
            var dirty = Path.Combine(source, "Collectors/Browser/untracked.txt");
            File.AppendAllText(dirty, " working edit");
            await Deploy.Run(source, root, Platforms.CurrentRid, dotnet, _ => jobs, host, output, default);
            var instance = Instance.Open(root);
            var store = instance.Store;
            var manifest = ReleaseManifest.Read(store.Manifest);
            Check(instance.Name == "dev" && manifest.Version is null && !manifest.Source.Clean &&
                !File.ReadAllText(store.Manifest).Contains("\"checkout\"") && manifest.Files.ContainsKey("collectors/browser/extension/manifest.json") &&
                manifest.Files.Keys.Any(key => key.StartsWith("host/")),
                "deploy installs the dirty working tree for dev and always includes the host");
            Check(manifest.InstalledAtUtcMs is > 0, "install records its time");
            var platformIcon = Platforms.CurrentRid.StartsWith("win", StringComparison.Ordinal) ? "windows" : "macos";
            var extension = ChromeExtension.DirectoryFor(instance);
            Check(File.ReadAllText(Path.Combine(extension, "icons", "16.png")) == $"{platformIcon} 16" &&
                File.ReadAllText(Path.Combine(extension, "panel.html")) == "panel" &&
                File.ReadAllText(Path.Combine(extension, "theme.css")) == "theme" &&
                !Directory.EnumerateFiles(extension, "nested.html", SearchOption.AllDirectories).Any(),
                "the extension carries this platform's icons and top-level HTML and CSS files");
            var extensionManifest = Path.Combine(ChromeExtension.DirectoryFor(instance), "manifest.json");
            using var builtExtension = JsonDocument.Parse(File.ReadAllText(extensionManifest));
            Check(builtExtension.RootElement.GetProperty("version_name").GetString() == "dev · " + manifest.Identity[..8],
                "the deployed extension reports the package version");
            var firstVersion = builtExtension.RootElement.GetProperty("version").GetString();
            var firstWorker = builtExtension.RootElement.GetProperty("background").GetProperty("service_worker").GetString()!;
            Check(firstWorker == $"worker-{manifest.Identity}.js" && File.Exists(Path.Combine(extension, firstWorker)),
                "the registered worker URL identifies the running browser build");
            using var sourceExtension = JsonDocument.Parse(File.ReadAllText(Path.Combine(source, DevCommand.ExtensionDirectory, "manifest.json")));
            Check(!sourceExtension.RootElement.TryGetProperty("version_name", out _), "the source extension manifest stays unlabelled");
            Check(File.ReadAllLines(Path.Combine(fixture, "host-events")).SequenceEqual(["capture start"]) &&
                output.ToString().Contains(ChromeExtension.DirectoryFor(instance)) &&
                output.ToString().Contains(ChromeExtension.Id(ChromeExtension.DirectoryFor(instance))), "first deploy starts capture and prints the new extension path and ID");

            output.GetStringBuilder().Clear();
            await Repository.Query("git", source, default, ["update-ref", "--no-deref", "HEAD", manifest.Source.Commit]);
            File.AppendAllText(dirty, " another edit");
            await Deploy.Run(source, root, Platforms.CurrentRid, dotnet, _ => jobs, host, output, default);
            var updated = ReleaseManifest.Read(store.Manifest);
            using var nextExtension = JsonDocument.Parse(File.ReadAllText(extensionManifest));
            var nextVersion = nextExtension.RootElement.GetProperty("version").GetString();
            var nextWorker = nextExtension.RootElement.GetProperty("background").GetProperty("service_worker").GetString()!;
            Check(nextWorker != firstWorker && File.Exists(Path.Combine(extension, nextWorker)) && !File.Exists(Path.Combine(extension, firstWorker)),
                "redeploy replaces the script and changes its URL so Chrome cannot reuse the cached worker");
            Check(nextVersion != firstVersion && Version.TryParse(nextVersion, out var numeric) &&
                numeric > new Version(0, 0, 0, 0) && nextVersion!.Split('.').All(part => ushort.TryParse(part, out _)),
                "a changed dev build changes Chrome's numeric service worker registration version");
            Check(File.ReadAllLines(Path.Combine(fixture, "host-events")).Length == 1 &&
                !output.ToString().Contains("Chrome extension") && output.ToString().Contains("host: installed") &&
                updated.Identity != manifest.Identity && updated.Source.Branch is null,
                "redeploy replaces the whole build, keeps capture running and prints no extension instructions");

            output.GetStringBuilder().Clear();
            var publishes = Published().Length;
            await Repository.Query("git", source, default, ["symbolic-ref", "HEAD", "refs/heads/review"]);
            await Repository.Query("git", source, default, ["update-ref", "refs/heads/review", updated.Source.Commit]);
            // Seed stale source fields with the same installed package identity.
            jobs.Changes.Clear();
            (updated with { Source = updated.Source with { Commit = new string('0', 40), Clean = true } }).Write(store.Manifest);
            await Deploy.Run(source, root, Platforms.CurrentRid, dotnet, _ => jobs, host, output, default);
            var refreshed = ReleaseManifest.Read(store.Manifest);
            using var status = new StringWriter();
            await CaptureStatus.Write(instance, jobs, true, status, default);
            using var statusJson = JsonDocument.Parse(status.ToString());
            var statusSource = statusJson.RootElement.GetProperty("source");
            Check(output.ToString().Contains("No changes.") &&
                Published().Length == publishes && jobs.Changes.Count == 0 &&
                File.ReadAllLines(Path.Combine(fixture, "host-events")).Length == 1 &&
                refreshed.HasSameBuild(updated) && refreshed.InstalledAtUtcMs == updated.InstalledAtUtcMs &&
                refreshed.Source.Commit == updated.Source.Commit && statusSource.GetProperty("branch").GetString() == "review" &&
                statusSource.GetProperty("commit").GetString() == updated.Source.Commit &&
                !statusSource.GetProperty("clean").GetBoolean(), "unchanged deploy refreshes status source without building or installing");

            var previous = File.ReadAllText(store.Manifest);
            const string rid = Platforms.CurrentRid;
            await ReleaseBuild.CheckAot(source, root, rid, dotnet, output, default, host);
            Check(Published().Length == publishes && output.ToString().Contains("SKIP host"),
                "AOT skips a matching dev build");
            var edit = Path.Combine(source, "Collectors", "Codex", "edit.txt");
            File.WriteAllText(edit, "new collector for AOT");
            await ReleaseBuild.CheckAot(source, root, rid, dotnet, output, default, host);
            var artifacts = Path.Combine(source, ".build", "aot", rid, "Orisumi.Cli");
            Check(Published().Length == publishes + 1 && Published().All(record => !Directory.Exists(record[0]) &&
                record[1] == artifacts) && Directory.Exists(artifacts) && File.ReadAllText(store.Manifest) == previous,
                "deploy and AOT share only the isolated dev artifacts directory, without installing AOT outputs");

            File.WriteAllText(edit, "must try publishing");
            File.WriteAllText(Path.Combine(fixture, "fail-publish"), "");
            await ExpectAsync<IOException>(
                () => ReleaseBuild.CheckAot(source, root, Platforms.CurrentRid, dotnet, output, default, host), "exited with code 17");
            await ExpectAsync<IOException>(
                () => Deploy.Run(source, root, Platforms.CurrentRid, dotnet, _ => jobs, host, output, default), "exited with code 17");
            Check(File.ReadAllText(store.Manifest) == previous && File.ReadAllLines(Path.Combine(fixture, "host-events")).Length == 1 &&
                Published().All(publish => !Directory.Exists(publish[0])),
                "failed publish preserves the installed manifest and removes temporary release paths");
            File.Delete(Path.Combine(fixture, "fail-publish"));

            File.WriteAllText(Path.Combine(fixture, "edit-during-publish"), "");
            await ExpectAsync<InvalidDataException>(
                () => Deploy.Run(source, root, Platforms.CurrentRid, dotnet, _ => jobs, host, output, default), "构建期间源码有改动");
            Check(File.ReadAllText(store.Manifest) == previous, "a source change during the build installs nothing");
            File.Delete(Path.Combine(fixture, "edit-during-publish"));
            File.Delete(Path.Combine(source, "Host", "Cli", "edited-during-publish.txt"));
            File.Delete(edit);
            await Release(source, fixture, dotnet, instance, host, jobs);

            var clean = Published().Select(record => record[1]).Where(path => path != artifacts).ToArray();
            Check(clean.Length >= 3 && clean.Distinct().Count() == clean.Length && !clean.Any(Directory.Exists),
                "local and official release builds use unique temporary artifacts directories and clean them up");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }
        Console.WriteLine("PASS: deploy with a temporary dev store, dirty builds, isolated build artifacts and capture start rules");

        async Task<int> RunHost(string executable, string[] arguments, TextWriter? writer, CancellationToken token)
        {
            Check(File.Exists(executable), "the host executable is present");
            if (arguments is ["describe"]) return await RunProcess.Run(executable, arguments, writer, token);

            switch (arguments)
            {
                case ["--store", var store, "install", var release]:
                    var fresh = Store.HostExecutableIn(Path.Combine(release, "host"));
                    Check(executable == fresh,
                        "install runs from the fresh release host");
                    var target = Instance.Open(store);
                    await InstallCommand.Run(target, release, jobs, platform, writer!, token);
                    return 0;
                case ["--store", var store, "capture", "start"]:
                    var instance = Instance.Open(store);
                    Check(executable == instance.Store.HostExecutable, "capture is started from the installed host");
                    File.AppendAllText(Path.Combine(fixture, "host-events"), "capture start\n");
                    await CaptureStartup.Start(instance, jobs, writer!, token);
                    return 0;
                case ["--store", var store, "capture", "status"]:
                    Check(executable == Instance.Open(store).Store.HostExecutable, "release reports the installed dev host's capture status");
                    writer!.WriteLine("dev health attention");
                    return 19;
                default:
                    return 2;
            }
        }
    }
}
