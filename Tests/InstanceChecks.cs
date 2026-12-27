#!/usr/bin/env dotnet
#:project ../Host/Cli/Orisumi.Cli.csproj
#:project ../Tools/Dev/Orisumi.Dev.csproj
#:include Fixtures/FixtureProgram.cs
#:include Fixtures/TemporaryGit.cs
#:include Fixtures/MemoryJobs.cs

using System.CommandLine;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Cli.Capture;
using Orisumi.Dev;
using Orisumi.Desktop;
using Orisumi.Core;

var checkout = Environment.CurrentDirectory;
var temp = Directory.CreateTempSubdirectory("orisumi-instance-check-");
FixtureProgram program;
try
{
    program = await FixtureProgram.Build(Under("fixture tool"));
    Resolution();
    GitHubVersions();
    Changelog();
    ReleaseDecisions();
    TaskDefinition();
    await AppLogin();
    CacheRetention();
    var source = Identity();
    await Task.WhenAll(source, Install(), RollbackChangedCollectors(), Update(), DeveloperCommands());
    // Only deployment and release change PATH, the build cache, working directory and console.
    await Deployment(await source);
    Console.WriteLine("Instance, identity, install, deploy, release and update checks passed.");
    return 0;
}
finally { TemporaryGit.Delete(temp); }

void Resolution()
{
    var root = Directory.CreateDirectory(Under("checkout"));
    var output = root.CreateSubdirectory("src/project/bin");
    File.WriteAllText(Path.Combine(root.FullName, "Orisumi.slnx"), "<Solution />");
    Expect<DirectoryNotFoundException>(() => Instance.Resolve(output.FullName));
    var prod = Instance.Create(Under("outer"), "prod");
    var dev = Instance.Create(Path.Combine(prod.Store.Root, "nested"), "dev");
    var installed = Directory.CreateDirectory(Path.GetDirectoryName(dev.Store.HostExecutable)!);
    Check(Instance.Resolve(installed.FullName).Store.Root == dev.Store.Root, "nearest instance.json wins");
    var other = Instance.Create(Under("other"), "test_codex");
    Check(prod.BrowserPort == 47810 && dev.BrowserPort == 47811 && other.BrowserPort == 47913, "instance ports");
    Check(Path.GetFileName(Instance.ProductionRoot()) == "Orisumi" &&
        Path.GetFileName(Instance.DevelopmentRoot()) == "Orisumi-dev", "default instance roots");
    Expect<ArgumentException>(() => Instance.Create(Under("invalid"), "../prod"));
    Orisumi.Dev.CheckCommand.Check[] sample = [new("Build", []), new("Schema", [], requiresBuild: true), new("OnCommand", [])];
    Check(Orisumi.Dev.CheckCommand.Select(sample, ["schema"]).Select(c => c.Name).SequenceEqual(["Build", "Schema"]) &&
        Orisumi.Dev.CheckCommand.Select(sample, ["build", "schema"]).Select(c => c.Name).SequenceEqual(["Build", "Schema"]) &&
        Orisumi.Dev.CheckCommand.Select(sample, ["oncommand"]).Select(c => c.Name).SequenceEqual(["OnCommand"]),
        "selecting a build-dependent check automatically prepends Build once");
    var standalone = new Orisumi.Dev.CheckCommand.Context(checkout, temp.FullName, Built: false);
    var built = standalone with { Built = true };
    Check(standalone.RunFile("Day").Arguments.SequenceEqual(["run", "--file", "Tests/DayChecks.cs"]) &&
        built.RunFile("Day").Arguments.Contains("-p:BuildProjectReferences=false") &&
        built.RunFile("Day").Arguments.Contains("-p:RestoreRecursive=false"),
        "only a successful Build allows file checks to skip reference builds and restores");
    if (OperatingSystem.IsWindows())
    {
        var instance = built.RunFile("Instance", referencesDev: true).Arguments;
        var onCommand = built.RunFile("OnCommand", referencesDev: true).Arguments;
        Check(instance.Contains("--artifacts-path") && !instance.Contains(built.DevArtifacts) &&
            !instance.Contains("-p:BuildProjectReferences=false") && onCommand.Contains(built.DevArtifacts) &&
            onCommand.Contains("-p:BuildProjectReferences=false"), "Windows isolates mixed Cli and Dev references from the running tool and Dev readers");
    }
    Check(ReleaseCommand.FormatUpdateCommand(new Version(6, 3, 0), "/tmp/a'b$c", "osx-arm64") == "orisumi update 6.3.0 --from '/tmp/a'\\''b$c'" &&
        ReleaseCommand.FormatUpdateCommand(new Version(6, 3, 0), @"E:\a'b$c", "win-x64") == @"orisumi update 6.3.0 --from 'E:\a''b$c'",
        "update command quotes special path characters literally per platform");
}

void TaskDefinition()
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

void GitHubVersions()
{
    var identity = new string('a', 40);
    Check(AndroidBuild.PackageVersion(new(7, 0, 0), AndroidBuild.Channel.Release, identity) == ("7.0.0", 70000) &&
        AndroidBuild.PackageVersion(new(7, 0, 0), AndroidBuild.Channel.Local, identity) == ("7.0.0-local.aaaaaaaa", 70000) &&
        AndroidBuild.PackageVersion(new(7, 1, 2), AndroidBuild.Channel.Dev, identity) == ("dev-aaaaaaaa", 70102),
        "Android labels distinguish build channels and only the product version determines versionCode");
    Expect<InvalidDataException>(() => AndroidBuild.PackageVersion(new(6, 100, 0), AndroidBuild.Channel.Release, identity));
    static object Release(string tag, string rid = "win-x64", bool draft = false, bool prerelease = false,
        string? version = null, string format = "tar.zst", string state = "uploaded")
    {
        var prefix = $"orisumi-{version ?? tag.TrimStart('v')}-{rid}";
        return new { tag_name = tag, draft, prerelease, assets = new[]
        {
            new { name = prefix + ".json", state = "uploaded" }, new { name = prefix + "." + format, state },
        } };
    }
    var releases = JsonSerializer.SerializeToElement(new[]
    {
        Release("v6.15.0", "osx-arm64"), Release("v6.14.0", draft: true), Release("v6.13.0", prerelease: true),
        Release("v7.0.0"), Release("6.12.0"), Release("v6.11.0", version: "6.10.0"), Release("v6.10.0"), Release("v6.9.0"),
        Release("v7.1.0", format: "tar.gz"), Release("v7.2.0", state: "starter"),
    });
    Check(UpdateCommand.SelectGitHubVersion(releases, null, "win-x64", 6) == new Version(6, 10, 0) &&
        UpdateCommand.SelectGitHubVersion(releases, null, "win-x64", 7) == new Version(7, 0, 0) &&
        UpdateCommand.SelectGitHubVersion(releases, null, "win-x64") == new Version(7, 0, 0) &&
        UpdateCommand.SelectGitHubVersion(releases, null, "osx-arm64") == new Version(6, 15, 0),
        "latest stable platform release follows the installed major when present");
    Expect<InvalidDataException>(() => UpdateCommand.SelectGitHubVersion(releases, null, "win-x64", 8));
    var explicitVersion = new Version(6, 15, 0);
    Check(UpdateCommand.SelectGitHubVersion(releases[0], explicitVersion, "osx-arm64") == explicitVersion, "explicit platform release");
    Expect<InvalidDataException>(() => UpdateCommand.SelectGitHubVersion(releases, null, "other"));
    Expect<InvalidDataException>(() => UpdateCommand.SelectGitHubVersion(releases[0], explicitVersion, "win-x64"),
        "v6.15.0 没有 win-x64 的发布包");
}

void Changelog()
{
    var parsed = ReleaseChangelog.Parse("""
        # Changelog

        ## [Unreleased]

        - 未发布草稿

        ## [5.7.0] - 2026-12-03

        新增能力。

        ```markdown
        ## 代码块内的标题不算版本节
        ```

        - 细节一项

        ## [5.6.1] - 2026-12-02

        - 修复一项

        [5.7.0]: https://example.com/releases/tag/v5.7.0
        [5.6.1]: https://example.com/releases/tag/v5.6.1
        """);
    Check(parsed.Count == 2 && parsed[0].Version == new Version(5, 7, 0) && parsed[0].Date == "2026-12-03" &&
        parsed[0].Notes.Contains("## 代码块内的标题不算版本节") &&
        parsed[1].Version == new Version(5, 6, 1) && parsed[1].Notes == "- 修复一项",
        "changelog parser skips [Unreleased], preserves fenced headings, and strips trailing link refs");
    Check(ReleaseChangelog.Resolve(parsed, null).Version == new Version(5, 7, 0) &&
        ReleaseChangelog.Resolve(parsed, "v5.6.1").Version == new Version(5, 6, 1),
        "changelog resolution picks top entry or normalized explicit version");

    Expect<InvalidDataException>(() => ReleaseChangelog.Parse("# Changelog\n\n## [v5.7.0]\n\n- oops"), "标题格式无效");
    Expect<InvalidDataException>(() => ReleaseChangelog.Parse("# Changelog\n\n## [5.7.0]\n\n- a\n\n## [5.7.0]\n\n- b"), "重复的版本");
    Expect<InvalidDataException>(() => ReleaseChangelog.Parse("# Changelog\n\n## [5.7.0]\n\n## [5.6.0]\n\n- a"), "变更说明为空");
    Expect<InvalidDataException>(() => ReleaseChangelog.Parse("# Changelog\n\n## [5.6.0]\n\n- a\n\n## [Unreleased]\n"), "必须位于已发布版本之前");
    Expect<InvalidDataException>(() => ReleaseChangelog.Resolve([], null), "没有可发布的版本节");
    Expect<InvalidDataException>(() => ReleaseChangelog.Resolve(parsed, "5.9.0"), "没有版本 5.9.0");

    var repoEntries = ReleaseChangelog.Read(checkout);
    Check(repoEntries.Count > 0 && repoEntries[0].Version >= new Version(5, 6, 1),
        "repository CHANGELOG.md parses cleanly");
}

async Task AppLogin()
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

async Task<string> Identity()
{
    var source = DirectoryPaths.Resolve(Directory.CreateDirectory(Under("fixture checkout")).FullName);
    const string browser = "Collectors/Browser/Orisumi.Collectors.Browser.csproj";
    const string project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""";
    const string props = """
        <Project><ItemGroup>
          <ProjectReference Include="$(MSBuildThisFileDirectory)../Shared/Capture/Capture.csproj" />
        </ItemGroup></Project>
        """;
    var references = new Dictionary<string, Dictionary<string, Task<string[]>>>(StringComparer.Ordinal);
    Write(Repository.DevProject, "<Project />");
    Write("Directory.Build.props", "<Project />");
    Write("Collectors/Directory.Build.props", props);
    foreach (var path in new[] { Repository.CliProject, browser, "Collectors/Codex/Orisumi.Collectors.Codex.csproj",
        "Shared/Capture/Capture.csproj", "Shared/Core/Core.csproj" })
        Write(path, project);
    Write(Repository.CliProject, project.Replace("</Project>", """
        <ItemGroup><ProjectReference Include="../../Shared/Desktop/Desktop.csproj" /></ItemGroup></Project>
        """));
    Write("Shared/Desktop/Desktop.csproj", project);
    Write(Repository.SupervisorProject, project.Replace("</Project>", """
        <ItemGroup><ProjectReference Include="../../../../Shared/SupervisorDependency/Dependency.csproj" /></ItemGroup></Project>
        """));
    Write("Shared/SupervisorDependency/Dependency.csproj", project);
    Write(Repository.AppProject, project.Replace("</Project>", """
        <ItemGroup><ProjectReference Include="../../../../Shared/AppDependency/Dependency.csproj" /></ItemGroup></Project>
        """));
    Write("Shared/AppDependency/Dependency.csproj", project);
    Write(Repository.WindowProject, project);
    Write("Shared/Desktop/Installation.cs", "initial installation");
    Write("Collectors/Browser/Platforms/MacOS/Browser.cs", "Mac browser");
    Write("Collectors/Browser/Platforms/Windows/Browser.cs", "Windows browser");
    Write("Shared/Directory.Build.props", """
        <Project><ItemGroup Condition="'$(MSBuildProjectName)' == 'Capture'">
          <ProjectReference Include="$(MSBuildThisFileDirectory)Core/Core.csproj" />
        </ItemGroup></Project>
        """);
    Write("Collectors/Browser/Extension/manifest.json", """{"name":"Browser","background":{"type":"module"}}""");
    Write("Collectors/Browser/Extension/test/test.mjs", "test");
    Write("Collectors/Browser/Extension/panel.html", "panel");
    Write("Collectors/Browser/Extension/theme.css", "theme");
    Write("Collectors/Browser/Extension/test/nested.html", "nested");
    foreach (var platform in new[] { "macos", "windows" })
    foreach (var size in new[] { 16, 32, 48, 128 })
        Write($"Collectors/Browser/Extension/icons/{platform}-{size}.png", $"{platform} {size}");
    Write("Collectors/Browser/Tests/test.cs", "test");
    Write("Shared/Core/Tests/test.cs", "test");
    Write("Collectors/Browser/Program.cs", "browser");
    Write("Collectors/Codex/Program.cs", "codex");
    Write(".gitignore", "/Collectors/Browser/ignored\nbin/\nobj/\n");
    await Git("init", "-q");
    await Git("add", "-A");

    var index = Path.Combine(source, ".git", "index");
    var originalIndex = File.ReadAllBytes(index);
    var otherRid = Platforms.Current == "macos" ? "win-x64" : "osx-arm64";
    var baseline = await Task.WhenAll(Id(), Id(otherRid), HostId(Platforms.CurrentRid), HostId(otherRid));
    var (initial, otherIdentity) = (baseline[0], baseline[1]);
    Check(initial == await Id(), "same content produces the same identity");
    Write("Shared/Desktop/Installation.cs", "updated installation");
    Check(await HostId(Platforms.CurrentRid) != baseline[2] && await HostId(otherRid) != baseline[3] && await Id() == initial,
        "desktop installation changes both host identities and leaves the browser alone");
    var macHost = await HostId("osx-arm64");
    var windowsHost = await HostId("win-x64");
    Write("Viz/Server/Program.cs", "independent service");
    Write("Viz/src/main.tsx", "frontend");
    Check(await HostId("osx-arm64") == macHost && await HostId("win-x64") == windowsHost,
        "Viz service and frontend are independent of both desktop hosts");
    Write("Host/Platforms/MacOS/App/App.swift", "updated mac app");
    Check(await HostId("osx-arm64") != macHost && await HostId("win-x64") == windowsHost,
        "the Swift app contributes only to the macOS host identity");
    macHost = await HostId("osx-arm64");
    Write("Host/Platforms/Windows/Supervisor/Program.cs", "updated Windows supervisor");
    Check(await HostId("win-x64") != windowsHost && await HostId("osx-arm64") == macHost,
        "the Windows supervisor contributes only to the Windows host identity");
    windowsHost = await HostId("win-x64");
    Write("Shared/SupervisorDependency/Dependency.cs", "updated dependency");
    Check(await HostId("win-x64") != windowsHost && await HostId("osx-arm64") == macHost,
        "a reference unique to the supervisor contributes only to the Windows host identity");
    windowsHost = await HostId("win-x64");
    Write("Host/Platforms/Windows/App/Icon/AppIcon.png", "updated tray icon");
    Check(await HostId("win-x64") != windowsHost && await HostId("osx-arm64") == macHost,
        "the tray app contributes only to the Windows host identity");
    windowsHost = await HostId("win-x64");
    Write("Shared/AppDependency/Dependency.cs", "updated app dependency");
    Check(await HostId("win-x64") != windowsHost && await HostId("osx-arm64") == macHost,
        "a reference unique to the tray app contributes only to the Windows host identity");
    windowsHost = await HostId("win-x64");
    Write("Host/Platforms/Windows/Window/MainWindow.cs", "updated window");
    Check(await HostId("win-x64") != windowsHost && await HostId("osx-arm64") == macHost,
        "the window contributes only to the Windows host identity");
    var otherPlatform = Platforms.Current == "macos" ? "Windows" : "MacOS";
    Write($"Collectors/Browser/Platforms/{otherPlatform}/Browser.cs", "changed other platform");
    Check(await Id() == initial && await Id(otherRid) != otherIdentity,
        "only the target platform implementation contributes to a component identity");
    Check(ProgramDescription.ExecutableName("browser", "win-x64") == "orisumi-browser.exe" &&
        ProgramDescription.ExecutableName("browser", "osx-arm64") == "orisumi-browser" &&
        ReleaseVersion.AssetPrefix(new Version(5, 0, 0), "win-x64") == "orisumi-5.0.0-win-x64" &&
        !Platforms.Runs("macos", "win-x64"), "artifact names and eligible sources use the requested RID");

    Write("Collectors/Browser/ignored", "ignored");
    Check(initial == await Id(), "ignored untracked input does not change the identity");
    Write("Collectors/Browser/Program.cs", "dirty browser");
    Check(initial != await Id(), "unstaged input changes the identity");
    Write("Collectors/Browser/Program.cs", "browser");
    Write("Collectors/Browser/untracked.txt", "untracked");
    var untracked = await Id();
    Check(untracked != initial, "untracked input changes the identity");
    foreach (var path in new[] { "Collectors/Browser/Extension/test/test.mjs", "Collectors/Browser/Tests/test.cs",
        "Shared/Core/Tests/test.cs", "Collectors/Codex/Program.cs" })
        File.AppendAllText(Path.Combine(source, path), " changed");
    Check(await Id() == untracked, "test directories and unrelated components are excluded");

    Write("Shared/Core/Core.csproj", project + "\n<!-- referenced -->");
    var referenced = await Id();
    Check(referenced != untracked, "transitive references evaluated through props count");
    Write("Shared/Directory.Build.props", File.ReadAllText(Path.Combine(source, "Shared/Directory.Build.props")) + "\n<!-- props -->");
    var withProps = await Id();
    Check(withProps != referenced, "ancestor Directory.Build.props counts");
    Write("Shared/Directory.Packages.props", "<Project />");
    var beforeCommit = await Id();
    Check(beforeCommit != withProps, "ancestor Directory.Packages.props counts");
    Check(File.ReadAllBytes(index).SequenceEqual(originalIndex), "the real index is byte-for-byte unchanged");

    await Git("add", "-A");
    var tree = (await Git("write-tree")).Trim();
    var identity = new Dictionary<string, string>
    {
        ["GIT_AUTHOR_NAME"] = "Orisumi fixture", ["GIT_AUTHOR_EMAIL"] = "fixture@example.invalid",
        ["GIT_COMMITTER_NAME"] = "Orisumi fixture", ["GIT_COMMITTER_EMAIL"] = "fixture@example.invalid",
    };
    var commit = (await Repository.Query("git", source, default, ["commit-tree", tree, "-m", "identity fixture"], identity)).Trim();
    await Git("update-ref", "HEAD", commit);
    Check((await Git("status", "--porcelain")).Length == 0 && beforeCommit == await Id(),
        "committing the same working tree content preserves the identity");
    Console.WriteLine("PASS: worktree identity, recursive MSBuild references, props, exclusions, clean tree and unchanged index");
    return source;

    Dictionary<string, Task<string[]>> References(string rid)
    {
        if (!references.TryGetValue(rid, out var cache)) references.Add(rid, cache = new(StringComparer.Ordinal));
        return cache;
    }
    Task<string> HostId(string rid) => ComponentIdentity.Read(source, "Host", Repository.HostProjects(rid), rid,
        RunProcess.Dotnet, default, References(rid));
    Task<string> Id(string rid = Platforms.CurrentRid) => ComponentIdentity.Read(source, "Collectors/Browser", [browser], rid,
        RunProcess.Dotnet, default, References(rid));
    Task<string> Git(params string[] args) => Repository.Query("git", source, default, args);
    void Write(string name, string content)
    {
        if (Path.GetExtension(name) == ".csproj" || Repository.MSBuildFiles.Contains(Path.GetFileName(name)))
            references.Clear();
        var path = Path.Combine(source, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}

async Task RollbackChangedCollectors()
{
    var instance = Instance.Create(Under("transaction store"), "test_rollback");
    var platform = new FixtureInstallation();
    var jobs = new MemoryJobs();
    var first = Package("transaction old", instance, null, ("claude", 'a', "old-claude"), ("codex", 'b', "old-codex"));
    await InstallCommand.Run(instance, first, jobs, platform, TextWriter.Null, default);
    foreach (var program in await CollectorPrograms.Read(instance.Store.Root, default, temp.FullName))
        await jobs.Set(program.Description.Name, program.Job(instance.Store), default);

    var previousManifest = File.ReadAllText(instance.Store.Manifest);
    var previousJobs = jobs.Jobs.ToDictionary();
    var previousPayloads = previousJobs.Keys.ToDictionary(name => name, name => ReleaseManifest.HashFiles(instance.Store.Collector(name)));
    var upgrade = Package("transaction update", instance, null, ("claude", 'c', "new-claude"), ("codex", 'd', "new-codex"));
    jobs.Changes.Clear();
    jobs.Fail = "codex";
    await ExpectAsync<IOException>(() => InstallCommand.Run(instance, upgrade, jobs, platform, TextWriter.Null, default), "injected failure: codex");
    Check(jobs.Changes.SequenceEqual(["set claude", "set codex", "restore codex", "restore claude"]),
        $"failure after changing the second registration restores both in reverse order (actual: [{string.Join(", ", jobs.Changes)}])");
    Check(File.ReadAllText(instance.Store.Manifest) == previousManifest &&
        previousJobs.All(item => jobs.Jobs[item.Key] == item.Value) &&
        previousPayloads.All(item => ReleaseManifest.HashFiles(instance.Store.Collector(item.Key)).SequenceEqual(item.Value)),
        "the previous manifest, payloads and job specifications agree after rollback");
    Console.WriteLine("PASS: second collector failure restores both registrations and both installed payloads");
}

async Task Install()
{
    var instance = Instance.Create(Under("selective install"), "dev");
    var jobs = new MemoryJobs();
    var platform = new FixtureInstallation();
    Task Apply(string package) => InstallCommand.Run(instance, package, jobs, platform, TextWriter.Null, default);
    var first = Package("initial", instance, null, ("host", 'a', ""), ("browser", 'b', "capture"), ("codex", 'c', "capture"));
    using var unpacked = new StringWriter();
    var standalone = Store.HostExecutableIn(ReleaseManifest.ComponentDirectory(first, "host"));
    var binaries = Path.GetDirectoryName(standalone)!;
    var original = Path.Combine(binaries, "shared");
    File.WriteAllText(original, "original");
    File.CreateHardLink(Path.Combine(binaries, "launcher"), original);
    var firstManifest = ReleaseManifest.Read(Path.Combine(first, ReleaseManifest.FileName));
    firstManifest.Components["host"] = firstManifest.Components["host"] with
        { Files = ReleaseManifest.HashFiles(ReleaseManifest.ComponentDirectory(first, "host")) };
    firstManifest.Write(Path.Combine(first, ReleaseManifest.FileName));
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
    await Apply(Package("changed", instance, null, ("browser", 'd', "new-args"), ("codex", 'e', "stopped"), ("claude", 'f', "capture")));
    Check(jobs.Changes.SequenceEqual(["set browser", "set claude"]) &&
        jobs.Jobs["browser"].Spec!.Command[^1] == "new-args" && jobs.Jobs["codex"].Spec is null,
        "active replacements use their new arguments, new jobs start and stopped replacements stay stopped");
    jobs.Changes.Clear();
    await Apply(Package("same host", instance, null, ("host", 'a', "")));
    Check(jobs.Changes.Count == 0 && ReleaseManifest.Read(instance.Store.Manifest).Components.Count == 4,
        "identical and omitted components keep their registrations and manifest entries");
    var previous = File.ReadAllText(instance.Store.Manifest);
    var invalid = Package("invalid release", instance, null, ("host", '1', ""));
    var path = Path.Combine(invalid, ReleaseManifest.FileName);
    var manifest = ReleaseManifest.Read(path);
    (manifest with { Channel = "local", Version = "8.0.0" }).Write(path);
    await ExpectAsync<InvalidDataException>(() => Apply(invalid), "完整");
    (manifest with { Platform = "other" }).Write(path);
    await ExpectAsync<InvalidDataException>(() => Apply(invalid), "发布平台");
    (manifest with { Instance = "prod" }).Write(path);
    await ExpectAsync<InvalidDataException>(() => Apply(invalid), "目标实例");
    manifest.Write(path);
    File.AppendAllText(Store.HostExecutableIn(ReleaseManifest.ComponentDirectory(invalid, "host")), "tampered");
    await ExpectAsync<InvalidDataException>(() => Apply(invalid), "SHA-256");
    File.WriteAllText(path, "{}");
    await ExpectAsync<JsonException>(() => Apply(invalid));
    Check(File.ReadAllText(instance.Store.Manifest) == previous && jobs.Changes.Count == 0,
        "invalid releases preserve the manifest and registrations");
    using var status = new StringWriter();
    await CaptureStatus.Write(instance, jobs, false, status, default);
    Check(status.ToString().Contains("dev · 01234567*") && !status.ToString().Contains(new string('a', 40)),
        "text status shows the dev checkout, not component identifiers");
    ChangeContract(SegmentContract.Version + 1);
    await ExpectAsync<MigrationRequiredException>(() => CaptureStartup.Start(instance, jobs, output: TextWriter.Null, default), "迁移");
    Check(jobs.Changes.Count == 0, "migration guard preserves active registrations");
    ChangeContract(SegmentContract.Version);
    if (OperatingSystem.IsMacOS())
    {
        await Apply(Package("optional", instance, null, ("xiaomi", '1', "capture")));
        using var optional = new StringWriter();
        await CaptureStatus.Write(instance, jobs, true, optional, default);
        Check(jobs.Changes.Count == 0 && !optional.ToString().Contains("\"xiaomi\""),
            "an unconfigured optional collector stays off and out of status on install");
        File.WriteAllText(instance.Store.XiaomiConfig, """{"from":"2026-12-18"}""");
        await CaptureStartup.Start(instance, jobs, TextWriter.Null, default);
        Check(jobs.Jobs["xiaomi"].Supervised, "configured collector is running");
        File.Delete(instance.Store.XiaomiConfig);
        await Apply(Package("disabled", instance, null, ("xiaomi", '2', "capture")));
        Check(!jobs.Jobs["xiaomi"].Supervised && jobs.Jobs["browser"].Supervised,
            "update removes a disabled registration without stopping other collectors");
    }
    await CaptureStartup.Stop(instance, jobs, TextWriter.Null, default);
    Check(jobs.Jobs.Values.All(job => !job.Supervised), "stop removes every active job");
}

void CacheRetention()
{
    var root = Under("cache retention");
    var input = Directory.CreateDirectory(Under("native output")).FullName;
    var entries = Enumerable.Range(1, 4)
        .Select(i => BuildCache.Create(root, Platforms.CurrentRid, "browser", new string('a', 40), "0.0.0", $"sdk-{i}"))
        .ToArray();
    for (var i = 0; i < 3; i++)
    {
        File.WriteAllText(Path.Combine(input, "binary"), i.ToString());
        entries[i].Save(input);
    }
    // Make the recency order explicit even on filesystems with coarse timestamps.
    foreach (var file in Directory.GetFiles(root, "binary", SearchOption.AllDirectories))
    {
        var entry = Directory.GetParent(file)!.Parent!;
        entry.LastWriteTimeUtc = DateTime.UtcNow.AddDays(int.Parse(File.ReadAllText(file)) - 4);
    }
    Check(entries[0].Restore(Under("revisited")) && !entries[3].Restore(Under("other sdk")),
        "cache lookups distinguish toolchains and refresh recency");
    entries[3].Save(input);
    Check(!entries[1].Restore(Under("evicted")) && entries[0].Restore(Under("retained")) &&
        entries[2].Restore(Under("recent")) && entries[3].Restore(Under("latest")),
        "the last three native builds survive in access order");
}

async Task Deployment(string source)
{
    var fixture = Directory.CreateDirectory(Under("deploy tools")).FullName;
    var jobs = new MemoryJobs();
    var platform = new FixtureInstallation();
    var root = Under("dev store '中文");
    var dotnet = program.Tool(fixture, "publish-fixture");
    File.WriteAllText(Path.Combine(fixture, "dotnet-path"), RunProcess.Dotnet);
    program.Tool(fixture, "npm");
    var path = Environment.GetEnvironmentVariable("PATH");
    using var output = new StringWriter();
    var host = new FixtureHost(RunHost);
    var cache = Under("native cache");
    var previousCache = Environment.GetEnvironmentVariable("ORISUMI_BUILD_CACHE");
    string[] Published() => Directory.GetFiles(fixture, "published-*").Select(File.ReadAllText).ToArray();
    try
    {
        Environment.SetEnvironmentVariable("PATH", fixture + Path.PathSeparator + path);
        Environment.SetEnvironmentVariable("ORISUMI_BUILD_CACHE", cache);
        var dirty = Path.Combine(source, "Collectors/Browser/untracked.txt");
        File.AppendAllText(dirty, " working edit");
        await Deploy.Run(source, root, ["browser"], Platforms.CurrentRid, dotnet, _ => jobs, host, output, default);
        var instance = Instance.Open(root);
        var store = instance.Store;
        var manifest = ReleaseManifest.Read(store.Manifest);
        Check(instance.Name == "dev" && manifest.Version is null && !manifest.Source.Clean &&
            !File.ReadAllText(store.Manifest).Contains("\"checkout\"") && manifest.Components.Keys.Order().SequenceEqual(["browser", "host"]),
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
        Check(builtExtension.RootElement.GetProperty("version_name").GetString() == "dev · " + manifest.Components["browser"].Identity[..8],
            "the deployed extension reports the browser component version");
        var firstVersion = builtExtension.RootElement.GetProperty("version").GetString();
        var firstWorker = builtExtension.RootElement.GetProperty("background").GetProperty("service_worker").GetString()!;
        Check(firstWorker == $"worker-{manifest.Components["browser"].Identity}.js" && File.Exists(Path.Combine(extension, firstWorker)),
            "the registered worker URL identifies the running browser build");
        using var sourceExtension = JsonDocument.Parse(File.ReadAllText(Path.Combine(source, DevCommand.ExtensionDirectory, "manifest.json")));
        Check(!sourceExtension.RootElement.TryGetProperty("version_name", out _), "the source extension manifest stays unlabelled");
        Check(File.ReadAllLines(Path.Combine(fixture, "host-events")).SequenceEqual(["capture start"]) &&
            output.ToString().Contains(ChromeExtension.DirectoryFor(instance)) &&
            output.ToString().Contains(ChromeExtension.Id(ChromeExtension.DirectoryFor(instance))), "first deploy starts capture and prints the new extension path and ID");

        output.GetStringBuilder().Clear();
        await Repository.Query("git", source, default, ["update-ref", "--no-deref", "HEAD", manifest.Source.Commit]);
        File.AppendAllText(dirty, " another edit");
        await Deploy.Run(source, root, [], Platforms.CurrentRid, dotnet, _ => jobs, host, output, default);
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
            !output.ToString().Contains("Chrome extension") && !output.ToString().Contains("host:") &&
            updated.Components.ContainsKey("codex") && updated.Source.Branch is null,
            "redeploy builds only changed components, keeps running capture, adds new collectors and prints no extension instructions");

        output.GetStringBuilder().Clear();
        var publishes = Published().Length;
        await Repository.Query("git", source, default, ["symbolic-ref", "HEAD", "refs/heads/review"]);
        await Repository.Query("git", source, default, ["update-ref", "refs/heads/review", updated.Source.Commit]);
        // Seed stale source fields with the same installed component identities.
        (updated with { Source = updated.Source with { Commit = new string('0', 40), Clean = true } }).Write(store.Manifest);
        await Deploy.Run(source, root, [], Platforms.CurrentRid, dotnet, _ => jobs, host, output, default);
        var refreshed = ReleaseManifest.Read(store.Manifest);
        using var status = new StringWriter();
        await CaptureStatus.Write(instance, jobs, true, status, default);
        using var statusJson = JsonDocument.Parse(status.ToString());
        var statusSource = statusJson.RootElement.GetProperty("source");
        Check(output.ToString().Contains("No component changed.") &&
            Published().Length == publishes &&
            File.ReadAllLines(Path.Combine(fixture, "host-events")).Length == 1 &&
            refreshed.HasSameComponents(updated) && refreshed.InstalledAtUtcMs == updated.InstalledAtUtcMs &&
            refreshed.Source.Commit == updated.Source.Commit && statusSource.GetProperty("branch").GetString() == "review" &&
            statusSource.GetProperty("commit").GetString() == updated.Source.Commit &&
            !statusSource.GetProperty("clean").GetBoolean(), "unchanged deploy refreshes status source without building or installing");

        var previous = File.ReadAllText(store.Manifest);
        var missing = Under("missing dev store");
        const string rid = Platforms.CurrentRid;
        await ReleaseBuild.CheckAot(source, missing, ["browser"], rid, dotnet, output, default, host);
        Check(!Directory.Exists(missing) && Published().Length == publishes && output.ToString().Contains("CACHED browser"),
            "AOT reuses the deployed collector without creating a dev instance");

        var prod = Under("same numeric version");
        await ReleaseBuild.Build(source, prod, "prod", "0.0.0", ["browser"], rid, dotnet, default, host);
        Check(Published().Length == publishes && File.ReadAllText(Path.Combine(prod, "host/signature")) == "prod" &&
            File.ReadAllText(Path.Combine(store.Host, "signature")) == "dev" &&
            !Directory.GetFiles(cache, "signature", SearchOption.AllDirectories).Any(),
            "a shared native host is signed for the requested instance on every restore");

        output.GetStringBuilder().Clear();
        var edit = Path.Combine(source, "Collectors", "Codex", "edit.txt");
        File.WriteAllText(edit, "new collector for AOT");
        await ReleaseBuild.CheckAot(source, root, [], rid, dotnet, output, default, host);
        Check(output.ToString().Contains("SKIP host") && output.ToString().Contains("SKIP browser") &&
            Published().Length == publishes + 1 && Published().All(path => !Directory.Exists(path)) &&
            File.ReadAllText(store.Manifest) == previous,
            "AOT skips matching components, verifies changes in temporary directories and leaves dev untouched");

        var reuse = Under("reuse AOT");
        var built = await ReleaseBuild.Build(source, reuse, "dev", null, ["codex"], rid, dotnet, default, host, refreshed);
        Check(Published().Length == publishes + 1 && built.Components.Keys.SequenceEqual(["codex"]),
            "a changed component checked by AOT needs no second publish for Build");
        var executable = ProgramDescription.ExecutableName("codex", rid);
        var cached = Directory.GetFiles(Path.Combine(cache, rid, "codex"), executable, SearchOption.AllDirectories)
            .Single(file => File.ReadAllText(Path.Combine(Path.GetDirectoryName(file)!, "describe.json"))
                .Contains(built.Components["codex"].Identity));
        var hash = ReleaseManifest.HashFile(cached);
        File.AppendAllText(cached, "corrupt");
        await ReleaseBuild.CheckAot(source, root, ["codex"], rid, dotnet, output, default, host);
        Check(Published().Length == publishes + 2 && ReleaseManifest.HashFile(cached) == hash, "repair a corrupt cached executable");
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(cached);
            File.SetUnixFileMode(cached, mode & ~UnixFileMode.UserExecute);
            await ReleaseBuild.CheckAot(source, root, ["codex"], rid, dotnet, output, default, host);
            Check(File.GetUnixFileMode(cached).HasFlag(UnixFileMode.UserExecute), "repair a cached executable missing execute permission");
            publishes++;
        }
        File.Delete(cached);
        await ReleaseBuild.CheckAot(source, root, ["codex"], rid, dotnet, output, default, host);
        await ReleaseBuild.CheckAot(source, root, ["codex"], rid, dotnet, output, default, host);
        Check(Published().Length == publishes + 3 && ReleaseManifest.HashFile(cached) == hash && output.ToString().Contains("CACHED codex"),
            "a missing file is rebuilt once, then reused");
        Environment.SetEnvironmentVariable("ORISUMI_BUILD_CACHE", "off");
        await ReleaseBuild.CheckAot(source, root, ["codex"], rid, dotnet, output, default, host);
        Check(Published().Length == publishes + 4, "disabled caching forces publish");
        Environment.SetEnvironmentVariable("ORISUMI_BUILD_CACHE", cache);
        File.WriteAllText(edit, "must try publishing");
        File.WriteAllText(Path.Combine(fixture, "fail-publish"), "");
        await ExpectAsync<IOException>(
            () => ReleaseBuild.CheckAot(source, root, ["codex"], Platforms.CurrentRid, dotnet, output, default, host), "exited with code 17");
        await ExpectAsync<IOException>(
            () => Deploy.Run(source, root, ["codex"], Platforms.CurrentRid, dotnet, _ => jobs, host, output, default), "exited with code 17");
        Check(File.ReadAllText(store.Manifest) == previous && File.ReadAllLines(Path.Combine(fixture, "host-events")).Length == 1 &&
            Published().All(publish => !Directory.Exists(publish)),
            "failed publish preserves the installed manifest and removes temporary release paths");
        File.Delete(Path.Combine(fixture, "fail-publish"));

        File.WriteAllText(Path.Combine(fixture, "edit-during-publish"), "");
        await ExpectAsync<InvalidDataException>(
            () => Deploy.Run(source, root, ["codex"], Platforms.CurrentRid, dotnet, _ => jobs, host, output, default), "构建期间源码有改动");
        Check(File.ReadAllText(store.Manifest) == previous, "a source change during the build installs nothing");
        File.Delete(Path.Combine(fixture, "edit-during-publish"));
        File.Delete(Path.Combine(source, "Collectors", "Codex", "edited-during-publish.txt"));
        var afterEdit = Published().Length;
        await ReleaseBuild.CheckAot(source, root, ["codex"], rid, dotnet, output, default);
        Check(Published().Length == afterEdit + 1, "a source edit during publish cannot seed the cache");
        File.Delete(edit);
        await Release(source, fixture, dotnet, instance, host, jobs);

        var props = Path.Combine(source, "Collectors", "Directory.Build.props");
        var timestamp = File.GetLastWriteTimeUtc(props);
        var original = File.ReadAllText(props);
        Check((await References()).Contains("Capture.csproj"), "fixture reads the initial project reference");
        File.WriteAllText(props, original.Replace("Capture", "Desktop"));
        File.SetLastWriteTimeUtc(props, timestamp);
        Check((await References()).Contains("Desktop.csproj"), "fixture notices reference edits even with unchanged size and timestamp");

        Task<string> References() => Repository.Query(dotnet, source, default,
            ["msbuild", "Collectors/Codex/Orisumi.Collectors.Codex.csproj", "-nologo", "-getItem:ProjectReference"]);
    }
    finally
    {
        Environment.SetEnvironmentVariable("PATH", path);
        Environment.SetEnvironmentVariable("ORISUMI_BUILD_CACHE", previousCache);
    }
    Console.WriteLine("PASS: deploy with a temporary dev store, dirty builds, component selection and capture start rules");

    async Task<int> RunHost(string executable, string[] arguments, TextWriter? writer, CancellationToken token)
    {
        Check(File.Exists(executable), "the host executable is present");
        if (arguments is ["describe"]) return await RunProcess.Run(executable, arguments, writer, token);

        switch (arguments)
        {
            case ["--store", var store, "install", var release]:
                var fresh = Store.HostExecutableIn(ReleaseManifest.ComponentDirectory(release, "host"));
                Check(executable == (File.Exists(fresh) ? fresh : Instance.Open(store).Store.HostExecutable),
                    "install runs from the fresh release host, or the installed one when the host is unchanged");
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

static void ReleaseDecisions()
{
    var decision = new ReleaseDecision(new(6, 0, 0), Platforms.CurrentRid, false);
    ReleaseDecision.RequireMain("head", "refs/remotes/origin/main head");
    foreach (var reference in new[] { "", "refs/remotes/origin/main behind", "refs/remotes/origin/main/topic head" })
        Expect<InvalidDataException>(() => ReleaseDecision.RequireMain("head", reference), "请先推送");
    decision.RequireTag("head", null, true);
    decision.RequireTag("head", "head", false);
    Expect<InvalidDataException>(() => decision.RequireTag("head", "older", true), "顶部版本 v6.0.0");
    Expect<InvalidDataException>(() => decision.RequireTag("head", "older", true), "添加新版本节");
    Expect<InvalidDataException>(() => decision.RequireTag("head", "older", false), "与 HEAD 不同");

    var package = new ReleaseAsset(true, "sha256:ABC");
    var manifest = new ReleaseAsset(true, "sha256:def");
    var other = new ReleaseAsset(true, "sha256:other");
    var starter = new ReleaseAsset(false, null);
    const Publication both = Publication.UploadPackage | Publication.UploadManifest;
    foreach (var rid in ReleasePlan.PlatformsToCheck)
    foreach (var local in new[] { false, true })
    {
        var plan = decision with { Rid = rid, NoUpload = local };
        Check(plan.Target(false) == ReleaseTarget.SkipUnchanged, "unchanged platforms require no build or upload");
        var remote = new Dictionary<string, ReleaseAsset>();
        if (rid == ReleasePlan.Android)
        {
            Check(plan.Target(true) == ReleaseTarget.Android && plan.PackageName == "orisumi-6.0.0-android-arm64.apk",
                "Android uses a single APK");
            remote[plan.PackageName] = starter;
            Check(plan.Prepare(false, remote) == Preparation.Build &&
                plan.Publish(remote, "abc") == (local ? Publication.LocalOnly : Publication.UploadPackage), "resume APK upload");
            remote[plan.PackageName] = package;
            Check(plan.Prepare(false, remote) == Preparation.AlreadyPublished &&
                plan.Publish(remote, "abc") == (local ? Publication.LocalOnly : Publication.AlreadyPublished), "matching APK");
            if (!local) Expect<InvalidDataException>(() => plan.Publish(remote, "different"), "已有不同的");
            continue;
        }

        Check(plan.Target(true) == ReleaseTarget.Desktop && plan.Prepare(false, null) == Preparation.Build &&
            plan.Prepare(true, null) == Preparation.ReuseLocal, "build or reuse desktop release");
        (ReleaseAsset? Package, ReleaseAsset? Manifest, Publication? Expected)[] cases =
        [
            (null, null, both), (starter, null, both), (other, null, both),
            (package, null, Publication.UploadManifest), (package, starter, Publication.UploadManifest),
            (package, manifest, Publication.AlreadyPublished),
            (null, manifest, null), (starter, manifest, null), (other, manifest, null),
            (package, other, null), (package, new(true, null), null), (new(true, null), manifest, null),
        ];
        foreach (var item in cases)
        {
            remote.Clear();
            if (item.Package is { } archive) remote.Add(plan.PackageName, archive);
            if (item.Manifest is { } json) remote.Add(plan.ManifestName, json);
            if (item.Manifest is { Uploaded: true })
                Expect<InvalidDataException>(() => plan.Prepare(false, remote), $"已有 {rid} 的清单，本地没有可复用");
            else
                Check(plan.Prepare(false, remote) == Preparation.Build, "incomplete upload permits rebuild");
            Check(plan.Prepare(true, remote) == Preparation.ReuseLocal, "reuse before checking remote digests");
            if (item.Expected is null)
                Expect<InvalidDataException>(() => plan.Publish(remote, "abc", "DEF"), $"已有 {rid} 的清单，远端清单或发布包与本地不一致");
            else
                Check(plan.Publish(remote, "abc", "DEF") == (local ? Publication.LocalOnly : item.Expected),
                    $"desktop upload plan for {item}");
        }
    }
}

async Task Release(string source, string fixture, string dotnet, Instance dev, IHostBuilder host, MemoryJobs jobs)
{
    var cachedQueries = Directory.GetFiles(fixture, "msbuild-*").Length;
    var commands = new RootCommand();
    DevPlatform.AddCommands(commands);
    Check(commands.Subcommands.Any(command => command.Name == "release"), "release is registered on the current platform");
    var rid = Platforms.CurrentRid;
    var remote = Directory.CreateDirectory(Path.Combine(fixture, "remote")).FullName;
    program.Tool(fixture, "gh");
    var installed = ReleaseManifest.Read(dev.Store.Manifest);
    using var output = new StringWriter();
    // Exercise the actual option parser before this checkout even has an origin or changelog.
    var custom = Directory.CreateDirectory(Under("custom packages")).FullName;
    var older = $"orisumi-7.0.0-{rid}.json";
    File.WriteAllText(Path.Combine(custom, older), "keep");
    var missing = Under("absent dev");
    var cli = new RootCommand { ReleaseCommand.Create(rid, host, dotnet) };
    var config = new InvocationConfiguration { EnableDefaultExceptionHandler = false };
    var previousDirectory = Environment.CurrentDirectory;
    try
    {
        Environment.CurrentDirectory = source;
        File.WriteAllText("Orisumi.slnx", "<Solution />");
        foreach (var option in new[] { "--local", "--plan", "--verify" })
            await ExpectAsync<ArgumentException>(() => cli.Parse(["release", option, "--no-upload"]).InvokeAsync(config), "--no-upload");
        var sourceState = await ReleaseBuild.Source(source, default);
        Check(await cli.Parse(["release", "--local", "8.0.0", "--out", custom, "--dev-store", missing]).InvokeAsync(config) == 0,
            "build a local package without a remote or dev store");
        var prefix = $"orisumi-8.0.0-{rid}";
        var built = ReleaseManifest.Read(Path.Combine(custom, prefix + ".json"));
        Check(built is { Channel: "local", Instance: "prod", Version: "8.0.0", Source.Clean: false } &&
            built.Source == sourceState && built.HasSameComponents(installed) &&
            built.Package == new ReleasePackage(prefix + ".tar.zst", ReleaseManifest.HashFile(Path.Combine(custom, prefix + ".tar.zst"))) &&
            File.Exists(Path.Combine(custom, older)) && !Directory.Exists(missing) && Events().Length == 0,
            "local builds include every component, record dirty sources and preserve older custom output");
        File.WriteAllText(ReleaseChangelog.FileName, "# Changelog\n\n## [7.1.0]\n\n- local\n");
        var officialDir = Directory.CreateDirectory("bin/release").FullName;
        var officialSentinel = Path.Combine(officialDir, $"orisumi-7.1.0-{rid}.json");
        File.WriteAllText(officialSentinel, "official-release-untouched");
        var defaults = Directory.CreateDirectory("bin/local").FullName;
        File.WriteAllText(Path.Combine(defaults, older), "obsolete");
        Check(await cli.Parse(["release", "--local"]).InvokeAsync(config) == 0 &&
            File.Exists(Path.Combine(defaults, $"orisumi-7.1.0-{rid}.json")) && !File.Exists(Path.Combine(defaults, older)) &&
            File.ReadAllText(officialSentinel) == "official-release-untouched",
            "local defaults write to bin/local, prune obsolete local assets and never touch bin/release");
        File.Delete(officialSentinel);
        File.Delete(ReleaseChangelog.FileName);
    }
    finally { Environment.CurrentDirectory = previousDirectory; }

    var origin = Under("origin.git");
    await Git("init", "--bare", "--initial-branch=main", origin);
    await Git("remote", "add", "origin", origin);
    await Git("switch", "-C", "main");
    await Git("add", "-A");
    await Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false",
        "commit", "-m", "tested component inputs");
    await Refused(null, "请先推送");
    Check(File.Exists(Path.Combine(source, ".git", "FETCH_HEAD")), "release fetched the local origin");
    await Git("push", "origin", "main");
    File.WriteAllText(Path.Combine(remote, "head"), (await Git("rev-parse", "HEAD")).Trim());
    Expect<InvalidDataException>(() => ReleaseChangelog.Read(source), "缺少 CHANGELOG.md");
    await SetChangelog("""
        # Changelog

        ## [Unreleased]

        - 草稿条目

        ## [6.0.1]

        - 不要发布这一节。

        ## [6.0.0] - 2026-11-21

        - 首个受控正式发布。
        """);
    var entries = ReleaseChangelog.Read(source);
    Expect<InvalidDataException>(() => ReleaseChangelog.Resolve(entries, "6.9.7"), "没有版本 6.9.7");
    Expect<ArgumentException>(() => ReleaseChangelog.Resolve(entries, "6.2"), "无效的发布版本");
    Check(Events().Length == 0, "early refusals use no gh operation");
    var decision = new ReleaseDecision(new(6, 0, 0), rid, false);
    var components = new Dictionary<string, ReleaseComponent>(installed.Components)
    {
        ["codex"] = installed.Components["codex"] with { Identity = new string('0', 40) },
        ["extra"] = installed.Components["codex"],
    };
    components.Remove("browser");
    var identities = installed.Components.ToDictionary(item => item.Key, item => item.Value.Identity);
    Expect<InvalidDataException>(() => decision.RequireDev(identities, installed with { Components = components }),
        "browser, codex, extra");
    Expect<InvalidDataException>(() => decision.RequireDev(identities, null), "browser, codex, host");

    var local = Path.Combine(source, "bin", "release");
    var package = $"orisumi-6.0.0-{rid}.tar.zst";
    var manifest = $"orisumi-6.0.0-{rid}.json";
    var published = Path.Combine(remote, "v6.0.0");
    var remotePackage = Path.Combine(published, package);
    var remoteManifest = Path.Combine(published, manifest);
    var localPackage = Path.Combine(local, package);
    var localManifest = Path.Combine(local, manifest);
    var tool = Path.Combine(Directory.CreateDirectory(Path.Combine(source, "Tools", "Dev")).FullName, "unfinished.txt");
    File.WriteAllText(tool, "");
    await Refused(null, "Tools/Dev");
    File.Delete(tool);
    var builds = Builds();
    await Git("switch", "--detach");
    var unfinished = Path.Combine(source, "Collectors", "Codex", "unfinished.txt");
    File.WriteAllText(unfinished, "someone else is still writing this");
    var original = Console.Out;
    try
    {
        Environment.CurrentDirectory = source;
        Console.SetOut(output);
        Check(await cli.Parse(["release", "6.0.0", "--no-upload", "--dev-store", dev.Store.Root]).InvokeAsync(config) == 0,
            "package an official desktop release without uploading");
    }
    finally
    {
        Console.SetOut(original);
        Environment.CurrentDirectory = previousDirectory;
    }
    Check(File.Exists(unfinished) && (await Git("worktree", "list", "--porcelain")).Split("worktree ").Length == 2,
        "release builds the pushed commit in a checkout of its own, leaves unfinished work alone and cleans up");
    File.Delete(unfinished);
    var updateCommand = ReleaseCommand.FormatUpdateCommand(new Version(6, 0, 0), local, rid);
    var staged = ReleaseManifest.Read(localManifest);
    Check(Builds() == builds + 1 && staged.Channel == "release" && staged.HasSameComponents(installed) &&
        staged.Package?.Sha256 == ReleaseManifest.HashFile(localPackage) && Events().Length == 0,
        "no-upload rebuilds only the versioned host, reuses collector binaries across worktrees and writes both assets locally");
    Check(output.ToString().Contains($"dev installed_at_utc_ms: {installed.InstalledAtUtcMs}") &&
        output.ToString().Contains("dev health attention") && output.ToString().Contains("exit 19") &&
        output.ToString().Contains(updateCommand),
        "release prints dev health and the local update command");
    await Git("tag", "v6.0.0");
    await Run("v6.0.0");
    Check(Builds() == builds + 1 && output.ToString().Contains("Reusing local release") &&
        output.ToString().Contains("dev health attention") && ReleaseManifest.HashFile(remotePackage) == staged.Package!.Sha256,
        "upload the verified --no-upload package without rebuilding");
    Check(Events().SequenceEqual(["assets v6.0.0", "create v6.0.0", $"upload v6.0.0 {package}", $"upload v6.0.0 {manifest}"]),
        "create an empty release, then upload the package before the manifest without clobber on first upload");
    var first = ReadAssets("v6.0.0");
    Check(first.Version == "6.0.0" && first.Channel == "release" && first.DisplayVersion() == "6.0.0" &&
        first.Instance == "prod" && first.Source.Branch is null && first.HasSameComponents(installed) &&
        File.ReadAllText(Path.Combine(published, "notes")) == "- 首个受控正式发布。",
        "detached HEAD publishes prod with only the selected changelog notes");
    var prod = Instance.Create(Under("offline prod"), "prod");
    await UpdateCommand.Run(prod, "6.0.0", local, new FixtureInstallation(new MemoryJobs()), TextWriter.Null, default);
    Check(ReleaseManifest.Read(prod.Store.Manifest).Version == "6.0.0", "offline update installs the local package");
    using var displayed = new StringWriter();
    Check(await Commands.Create(displayed, prod.Store.Host).Parse(["--version"]).InvokeAsync() == 0 &&
        displayed.ToString().Trim() == "6.0.0", "CLI displays the official release installed on this instance");
    builds = Builds();
    var before = Events().Length;
    var publishedAssets = new Dictionary<string, ReleaseAsset>
    {
        [package] = new(true, "sha256:" + first.Package!.Sha256),
        [manifest] = new(true, "sha256:" + ReleaseManifest.HashFile(remoteManifest)),
    };
    ReleaseManifest? Cached() => ReleaseCommand.LocalRelease(local, decision, first.Source, installed);
    void RefuseInvalidLocal()
    {
        Check(Cached() is null, "reject an invalid local package");
        Expect<InvalidDataException>(() => decision.Prepare(false, publishedAssets), "本地没有可复用");
    }
    output.GetStringBuilder().Clear();
    Check(decision.Prepare(Cached() is not null, publishedAssets) == Preparation.ReuseLocal &&
        ReleaseCommand.ReportDesktopPublication(decision, publishedAssets, first.Package, local, output) == Publication.AlreadyPublished &&
        output.ToString().Contains("Already published") && !output.ToString().Contains("orisumi update"),
        "matching remote assets reuse the local release without uploads or update prompt");
    foreach (var conflict in new[] { manifest, package, null })
    {
        var assets = new Dictionary<string, ReleaseAsset>(publishedAssets);
        if (conflict is null) assets.Remove(package);
        else assets[conflict] = new(true, "sha256:other");
        output.GetStringBuilder().Clear();
        Expect<InvalidDataException>(() => ReleaseCommand.ReportDesktopPublication(decision, assets, first.Package, local, output),
            $"已有 {rid} 的清单");
        Check(output.ToString().Length == 0, "remote conflict refuses before printing the update command");
    }

    foreach (var invalid in new[]
    {
        first with { Source = first.Source with { Clean = false } },
        first with { Source = first.Source with { Commit = new string('0', 40) } },
        first with { Components = components },
        first with { Channel = "local" },
        first with { Version = "6.0.1" },
        first with { Package = first.Package with { Name = "another.tar.zst" } },
    })
    {
        Check(!decision.CanReuse(invalid, first.Source, installed), "reject local metadata before reading the archive");
        invalid.Write(localManifest);
        RefuseInvalidLocal();
    }
    var tamperedFiles = new Dictionary<string, ReleaseComponent>(first.Components)
    {
        ["codex"] = first.Components["codex"] with { Files = new Dictionary<string, string>(StringComparer.Ordinal) { ["tampered"] = new string('a', 64) } },
    };
    (first with { Components = tamperedFiles }).Write(localManifest);
    RefuseInvalidLocal();
    File.WriteAllText(localManifest, "{");
    RefuseInvalidLocal();
    File.Copy(remoteManifest, localManifest, overwrite: true);
    File.AppendAllText(localPackage, "tampered");
    RefuseInvalidLocal();
    File.Delete(localPackage);
    RefuseInvalidLocal();
    File.Copy(remotePackage, localPackage);
    Check(Builds() == builds && Events().Length == before, "retries reuse verified files and refuse invalid local assets before rebuilding a published platform");
    var savedRemoteManifest = File.ReadAllText(remoteManifest);
    try
    {
        File.AppendAllText(remoteManifest, " ");
        output.GetStringBuilder().Clear();
        await ExpectAsync<InvalidDataException>(() => Run("6.0.0", noUpload: true), $"已有 {rid} 的清单");
        Check(!output.ToString().Contains("orisumi update") && Builds() == builds,
            "end-to-end --no-upload refuses a conflicting remote manifest without rebuilding or printing update");
        output.GetStringBuilder().Clear();
        await ExpectAsync<InvalidDataException>(() => Run("6.0.0"), $"已有 {rid} 的清单");
        Check(!output.ToString().Contains("orisumi update") && Builds() == builds && !Events().Skip(before).Any(e => e.StartsWith("upload ")),
            "end-to-end release refuses a conflicting remote manifest without uploading");
    }
    finally { File.WriteAllText(remoteManifest, savedRemoteManifest); }

    await Git("switch", "main");
    await ChangeDesktop();
    await SetChangelog("""
        # Changelog

        ## [Unreleased]

        ## [6.1.0] - 2026-11-22

        - 第二版说明。

        ## [6.0.0] - 2026-11-21

        - 首个受控正式发布。
        """);
    var nextPackage = $"orisumi-6.1.0-{rid}.tar.zst";
    var nextManifest = $"orisumi-6.1.0-{rid}.json";
    var otherRid = rid == "win-x64" ? "osx-arm64" : "win-x64";
    var otherPackage = Path.Combine(local, $"orisumi-6.0.0-{otherRid}.tar.zst");
    var unrelatedNote = Path.Combine(local, "orisumi-notes.txt");
    File.WriteAllText(Path.Combine(local, $"orisumi-5.0.0-{rid}.tar.gz"), "old package format");
    File.WriteAllText(otherPackage, "other platform");
    File.WriteAllText(unrelatedNote, "keep me");
    File.WriteAllText(Path.Combine(local, nextManifest), "invalid");
    File.WriteAllText(Path.Combine(fixture, "edit-release"), "");
    await Refused(null, "构建改动了源码");
    File.Delete(Path.Combine(fixture, "edit-release"));
    Check(!File.Exists(Path.Combine(local, nextPackage)), "source edits during release never replace local assets");
    File.WriteAllText(Path.Combine(remote, "race-create"), "");
    File.WriteAllText(Path.Combine(remote, "fail-upload"), nextPackage);
    before = Events().Length;
    await ExpectAsync<IOException>(() => Run(null), "退出码 17");
    File.Delete(Path.Combine(remote, "race-create"));
    Check(Events().Skip(before).SequenceEqual(["create v6.1.0", "assets v6.1.0",
        $"upload v6.1.0 {nextPackage}"]) &&
        (await Git("rev-parse", "refs/tags/v6.1.0")).Trim() == (await Git("rev-parse", "HEAD")).Trim(),
        "after losing a create race, fetch the tag and check the release before uploading");
    Check(output.ToString().Contains(ReleaseCommand.FormatUpdateCommand(new Version(6, 1, 0), local, rid)) &&
        !File.Exists(Path.Combine(remote, "v6.1.0", nextPackage)), "local update is available before the first upload");
    var expectedFiles = new List<string> { nextPackage, nextManifest, Path.GetFileName(otherPackage), Path.GetFileName(unrelatedNote) };
    Check(Directory.GetFiles(local).Select(Path.GetFileName).Order().SequenceEqual(expectedFiles.Order()),
        "remove older releases only for this platform, preserving unrelated files");
    File.Delete(unrelatedNote);
    builds = Builds();
    File.WriteAllText(Path.Combine(remote, "v6.1.0", nextPackage), "partial");
    File.WriteAllText(Path.Combine(remote, "fail-upload"), nextManifest);
    before = Events().Length;
    await ExpectAsync<IOException>(() => Run(null), "退出码 17");
    Check(Builds() == builds && Events().Skip(before).SequenceEqual(["assets v6.1.0",
        $"upload v6.1.0 {nextPackage} --clobber", $"upload v6.1.0 {nextManifest}"]) &&
        ReleaseManifest.HashFile(Path.Combine(remote, "v6.1.0", nextPackage)) == ReleaseManifest.HashFile(Path.Combine(local, nextPackage)) &&
        !File.Exists(Path.Combine(remote, "v6.1.0", nextManifest)), "retry package upload without rebuilding");
    File.WriteAllText(Path.Combine(remote, "v6.1.0", nextManifest), "");
    Check((await ReleasePlan.Latest(source, default))[rid] == new Version(6, 0, 0),
        "an interrupted upload is not a release baseline");
    before = Events().Length;
    await Run(null);
    Check(Events().Skip(before).SequenceEqual(["assets v6.1.0", $"upload v6.1.0 {nextManifest} --clobber"]) &&
        output.ToString().Contains("Reusing local release") && Builds() == builds && ReadAssets("v6.1.0").Version == "6.1.0",
        "retry reuses the local build and completes a matching remote package with just its manifest");

    Check(decision.Target(await ReleasePlan.Changed(source, "HEAD", rid, new(6, 1, 0), default)) == ReleaseTarget.SkipUnchanged,
        "publishing a new version with unchanged platform inputs skips build and upload");
    await ChangeDesktop();
    await SetChangelog("""
        # Changelog

        ## [Unreleased]

        ## [6.13.0] - 2026-12-04

        - 最新版本。
        """);
    await Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "-c", "tag.gpgSign=false",
        "tag", "-a", "v6.13.0", "-m", "release", "HEAD");
    var existing = Directory.CreateDirectory(Path.Combine(remote, "v6.13.0")).FullName;
    File.WriteAllText(Path.Combine(existing, "notes"), "original");
    var otherManifest = Path.Combine(existing, $"orisumi-6.13.0-{otherRid}.json");
    File.WriteAllText(otherManifest, "other platform");
    await Run(null);
    Check(File.ReadAllText(Path.Combine(existing, "notes")) == "original" && File.ReadAllText(otherManifest) == "other platform" &&
        File.Exists(Path.Combine(existing, $"orisumi-6.13.0-{rid}.json")),
        "adding the second platform preserves the original notes and assets");
    Check(cachedQueries > 0 && Directory.GetFiles(fixture, "msbuild-*").Length == cachedQueries,
        "fresh worktrees reuse MSBuild references when project inputs are unchanged");
    File.WriteAllText(Path.Combine(published, $"orisumi-6.0.0-{otherRid}.tar.zst"), "package");
    File.WriteAllText(Path.Combine(published, $"orisumi-6.0.0-{otherRid}.json"), "manifest");
    File.WriteAllText(Path.Combine(remote, "v6.1.0", "orisumi-6.1.0-android-arm64.apk"), "apk");
    File.WriteAllText(Path.Combine(existing, "orisumi-6.13.0-android-arm64.apk"), "");
    var latest = await ReleasePlan.Latest(source, default);
    Check(latest[rid] == new Version(6, 13, 0) && latest[otherRid] == new Version(6, 0, 0) &&
        latest[ReleasePlan.Android] == new Version(6, 1, 0), "each platform uses its latest complete upload");
    await Targets("Directory.Build.targets", "win-x64", "osx-arm64", ReleasePlan.Android);
    await Targets("Directory.Packages.props", "win-x64", "osx-arm64", ReleasePlan.Android);
    await Targets("Shared/Core/Platforms/Desktop/ChromeExtension.cs", "win-x64", "osx-arm64");
    await Targets("Host/Platforms/Windows/Tray.cs", "win-x64");
    await Targets("Collectors/Xiaomi/New.cs", "osx-arm64");
    await Targets("Host/Platforms/Android/App/New.kt", ReleasePlan.Android);
    await Targets("Collectors/Sync/Peer.cs", "win-x64", "osx-arm64", ReleasePlan.Android);
    await Targets("Host/Cli/New.cs", "win-x64", "osx-arm64");
    await Targets("Host/Shell/text.json", "win-x64", "osx-arm64", ReleasePlan.Android);
    await Targets("Shared/Query/AndroidStream.cs", "win-x64", "osx-arm64", ReleasePlan.Android);
    await Targets("Viz/Server/Page.cs");
    await Targets("Collectors/Sync/Platforms/Linux/Program.cs");
    await Targets("Shared/Core/Platforms/Linux/Platforms.cs");
    await Targets("Shared/Core/Tests/New.cs");
    Console.WriteLine("PASS: local release reuse, offline update, parallel creation and resumable uploads");

    int Builds() => Directory.GetFiles(fixture, "published-*").Length;
    Task Run(string? version, bool noUpload = false)
    {
        output.GetStringBuilder().Clear();
        return ReleaseCommand.Run(source, version, dev.Store.Root, rid, dotnet, output, default, host, noUpload);
    }
    Task<string> Git(params string[] arguments) => Repository.Query("git", source, default, arguments);
    string[] Events() => File.Exists(Path.Combine(remote, "events")) ? File.ReadAllLines(Path.Combine(remote, "events")) : [];

    async Task Targets(string relative, params string[] expected)
    {
        var file = Path.Combine(source, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "new");
        var tree = await Repository.WorkTree(source, default);
        foreach (var target in ReleasePlan.PlatformsToCheck)
            Check(await ReleasePlan.Changed(source, tree, target, latest[rid], default) == expected.Contains(target),
                $"select {target} for {relative}");
        File.Delete(file);
    }

    async Task ChangeDesktop()
    {
        const string program = "Collectors/Codex/Program.cs";
        File.AppendAllText(Path.Combine(source, program), " changed");
        await Git("add", program);
        await Deploy.Run(source, dev.Store.Root, ["codex"], rid, dotnet, _ => jobs, host, output, default);
    }

    async Task SetChangelog(string markdown)
    {
        File.WriteAllText(Path.Combine(source, ReleaseChangelog.FileName), markdown.Replace("\r\n", "\n") + "\n");
        await Git("add", ReleaseChangelog.FileName);
        await Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false",
            "commit", "-m", "docs: update changelog");
        await Git("push", "origin", "main");
        File.WriteAllText(Path.Combine(remote, "head"), (await Git("rev-parse", "HEAD")).Trim());
    }

    async Task Refused(string? version, params string[] messages)
    {
        var before = Events().Length;
        try { await Run(version); }
        catch (InvalidDataException error)
        {
            Check(messages.All(message => error.Message.Contains(message)), error.Message);
            Check(!Events().Skip(before).Any(line => line.StartsWith("create ") || line.StartsWith("upload ")),
                "a refused release leaves the remote assets and notes alone");
            return;
        }
        throw new Exception("release should have refused: " + string.Join(", ", messages));
    }

    ReleaseManifest ReadAssets(string tag)
    {
        var directory = Path.Combine(remote, tag);
        var prefix = $"orisumi-{tag[1..]}-{Platforms.CurrentRid}";
        var expected = new List<string> { "notes", prefix + ".json", prefix + ".tar.zst" };
        Check(Directory.GetFiles(directory).Select(Path.GetFileName).Order().SequenceEqual(expected.Order()),
            "release uploads exactly the platform packages and manifest");
        var manifestPath = Path.Combine(directory, prefix + ".json");
        var release = ReleaseManifest.Read(manifestPath);
        using var json = JsonDocument.Parse(File.ReadAllText(manifestPath));
        Check(!json.RootElement.GetProperty("source").TryGetProperty("checkout", out _), "published source omits the checkout path");
        var archive = Path.Combine(directory, prefix + ".tar.zst");
        using var compressed = File.OpenRead(archive);
        Check(release.Package == new ReleasePackage(prefix + ".tar.zst", Convert.ToHexStringLower(SHA256.HashData(compressed))),
            "published manifest gives the package name and SHA-256");
        compressed.Position = 0;
        using var decompressed = new ZstdSharp.DecompressionStream(compressed);
        using var tar = new System.Formats.Tar.TarReader(decompressed);
        ReleaseManifest? packaged = null;
        string? extensionWorker = null;
        int sqliteCopies = 0, sqliteLinks = 0;
        while (tar.GetNextEntry() is { } entry)
        {
            if (Path.GetFileName(entry.Name) is "e_sqlite3.dll" or "libe_sqlite3.dylib")
            {
                if (entry.EntryType == System.Formats.Tar.TarEntryType.HardLink) sqliteLinks++;
                else sqliteCopies++;
            }
            switch (entry.Name.TrimStart('.', '/'))
            {
                case ReleaseManifest.FileName:
                    packaged = JsonSerializer.Deserialize(entry.DataStream!, ReleaseJson.Default.ReleaseManifest);
                    break;
                case "collectors/browser/extension/manifest.json":
                    using (var extension = JsonDocument.Parse(entry.DataStream!))
                    {
                        extensionWorker = extension.RootElement.GetProperty("background").GetProperty("service_worker").GetString();
                        Check(extension.RootElement.GetProperty("version").GetString() == release.Version,
                            "Chrome registers the packaged service worker under the release version");
                    }
                    break;
            }
        }
        Check(packaged is not null && packaged.Package is null && packaged.HasSameComponents(release), "package includes the release directory manifest");
        Check(sqliteCopies == 1 && sqliteLinks == release.Components.Count - 1, "package stores identical SQLite binaries once");
        Check(extensionWorker == $"worker-{release.Components["browser"].Identity}.js", "the packaged extension reports the browser component identity");
        return release;
    }
}

async Task Update()
{
    var jobs = new MemoryJobs();
    var platform = new FixtureInstallation(jobs);
    var prod = Instance.Create(Under("update prod"), "prod");
    var dev = Instance.Create(Under("update dev"), "dev");
    var store = prod.Store;
    var assets = Directory.CreateDirectory(Under("update assets")).FullName;
    string databaseId, secondId, observation, otherStream;
    using (var codex = new SegmentStreamWriter(store.Root, CodexSchema.Schema, "fixture"))
        (databaseId, observation) = (codex.StreamId, codex.CurrentPath);
    using (var claude = new SegmentStreamWriter(store.Root, ClaudeSchema.Schema, "fixture"))
        (secondId, otherStream) = (claude.StreamId, claude.CurrentPath);
    using (var connection = Open(otherStream))
        Sql(connection, """INSERT INTO _progress VALUES ('first','123')""");
    using var writer = Open(observation);
    Check(Sql(writer, "PRAGMA journal_mode=WAL") is "wal", "fixture must use WAL");
    Sql(writer, "PRAGMA wal_autocheckpoint=0");
    var baseline = DatabaseHash(observation);
    Sql(writer, "INSERT INTO _progress VALUES ('first','123')");
    Check(DatabaseHash(observation) == baseline, "fixture row is in WAL");

    Assets("5.0.1", 'a', 'b');
    Assets("5.1.0", 'a', 'b');
    Assets("5.2.0", 'a', 'c');
    Assets("5.10.0", 'd', 'c');
    await FirstUpdate();
    using var output = new StringWriter();
    await ExpectAsync<ArgumentException>(() => UpdateCommand.Run(dev, null, assets, platform, output, default), "prod");
    var archive = Asset("5.0.1", "tar.zst");
    File.Move(archive, archive + ".original");
    File.WriteAllText(archive, "tampered");
    await ExpectAsync<InvalidDataException>(() => Apply("5.0.1"), "安装包 SHA-256");
    File.Move(archive + ".original", archive, overwrite: true);
    Check(!File.Exists(store.Manifest) && !Directory.Exists(store.Backups), "hash refusal leaves the store unchanged");

    await Apply("v5.0.1");
    Check(output.ToString().Contains($"Installed 5.0.1.{Environment.NewLine}status 5.0.1") &&
        platform.StatusHosts.SequenceEqual([store.HostExecutable]), "first install prints status from the installed host");
    using var status = new StringWriter();
    await CaptureStatus.Write(prod, jobs, true, status, default);
    using var prodStatus = JsonDocument.Parse(status.ToString());
    Check(prodStatus.RootElement.GetProperty("version").GetString() == "5.0.1", "status reports the installed release version");
    Check(output.ToString().Contains("Installed 5.0.1.") && ReleaseManifest.ReadInstalled(store)?.InstalledAtUtcMs is > 0 &&
        !Directory.Exists(store.Backups), "a first install has no earlier version to back up");
    Check(platform.Installers is [var installer] && !DirectoryPaths.Contains(DirectoryPaths.Resolve(store.App), installer),
        "the downloaded host installs its own release");
    await CaptureStartup.Start(prod, jobs, output, default);
    jobs.Changes.Clear();

    File.Delete(Asset("5.1.0", "tar.zst"));
    var before = File.ReadAllText(store.Manifest);
    using var cliOutput = new StringWriter();
    var command = Commands.Create(new DesktopServices(_ => jobs, _ => platform), cliOutput);
    Check(await command.Parse(["--store", store.Root, "update", "5.1.0", "--from", assets]).InvokeAsync() == 0 &&
        cliOutput.ToString().Contains("up to date") && File.ReadAllText(store.Manifest) == before && jobs.Changes.Count == 0 &&
        platform.StatusHosts.Count == 1,
        "update --from exits before opening the archive when component identities already match");

    Sql(writer, "INSERT INTO _progress VALUES ('second','123')");
    platform.StatusCode = 7;
    await Apply("5.2.0");
    Check(output.ToString().Contains("Updated 5.0.1 -> 5.2.0.") && output.ToString().Contains("capture status") &&
        output.ToString().Contains("退出码 7"), "status failure leaves the update successful");
    platform.StatusCode = 0;
    using var localVersion = new StringWriter();
    Check(await Commands.Create(localVersion, store.Host).Parse(["--version"]).InvokeAsync() == 0 &&
        localVersion.ToString().Trim() == "5.2.0 (local · 01234567*)",
        "a collector-only update changes the local product version even when the host is retained");
    using var recorded = JsonDocument.Parse(File.ReadAllText(store.Manifest));
    Check(!recorded.RootElement.GetProperty("components").GetProperty("host").TryGetProperty("version", out _),
        "the component stores only identity and hashes");
    Check(Snapshot("5.0.1-local-01234567", "codex", databaseId) == "first,second" &&
        ReleaseManifest.Read(store.Manifest).Components["host"].Identity == new string('a', 40) &&
        jobs.Changes.SequenceEqual(["set codex"]),
        "updating a collector snapshots current observations, including WAL contents, and restarts only the changed collector");
    Check(Snapshot("5.0.1-local-01234567", "claude", secondId) == "first", "backup includes the second source");
    Check(Directory.GetDirectories(store.Backups).Length == 1, "the backup is retained");

    platform.InstallCode = 1;
    var installed = File.ReadAllText(store.Manifest);
    output.GetStringBuilder().Clear();
    await ExpectAsync<IOException>(() => Apply("5.10.0"), "5.10.0");
    Check(File.ReadAllText(store.Manifest) == installed && !output.ToString().Contains("Updated") && platform.StatusHosts.Count == 2,
        "a failed installer fails the update without querying status");
    platform.InstallCode = 0;

    Sql(writer, "INSERT INTO _progress VALUES ('third','123')");
    Assets("7.0.0", 'f', 'c');
    await Apply(null);
    Check(output.ToString().Contains($"Updated 5.2.0 -> 5.10.0.{Environment.NewLine}status 5.10.0"),
        "host upgrade prints new status after the version");
    const string original = "5.2.0-local-01234567";
    var retry = Path.GetFileName(Directory.GetDirectories(store.Backups, original + "-*").Single());
    Check(output.ToString().Contains("Updated 5.2.0 -> 5.10.0") &&
        retry.Length == original.Length + 15 && retry[(original.Length + 1)..].All(char.IsAsciiDigit) &&
        Snapshot(original, "codex", databaseId) == "first,second" &&
        Snapshot(retry, "codex", databaseId) == "first,second,third" &&
        Directory.GetDirectories(store.Backups).Length == 2,
        "local latest stays in the installed major and a retry preserves the failed attempt's snapshot");

    var localBuild = ReleaseManifest.Read(store.Manifest);
    var localId = new string('e', 40);
    localBuild.Components["host"] = localBuild.Components["host"] with { Identity = localId };
    localBuild.Write(store.Manifest);
    await Apply(null);
    Check(ReleaseManifest.Read(store.Manifest).Components["host"].Identity == localId,
        "automatic update must preserve a local build with the same version");

    await Apply("5.0.1");
    Check(output.ToString().Contains("Updated 5.10.0 -> 5.0.1") &&
        ReleaseManifest.Read(store.Manifest).Version == "5.0.1" &&
        Directory.GetDirectories(store.Backups).Select(Path.GetFileName).Order().SequenceEqual(["5.10.0-local-01234567", retry]),
        "an explicit downgrade updates normally and prunes all but the two most recent snapshots");
    Check(Snapshot("5.10.0-local-01234567", "claude", secondId) == "first", "a copied database is still present in the newest backup");
    (ReleaseManifest.Read(store.Manifest) with { Channel = "release" }).Write(store.Manifest);
    jobs.Changes.Clear();
    await Apply("5.0.1");
    Check(ReleaseManifest.Read(store.Manifest).Channel == "local" && jobs.Changes.Count == 0 &&
        Directory.Exists(Path.Combine(store.Backups, "5.0.1")),
        "changing the channel of the same build updates the manifest without moving running binaries");
    Assets("6.0.0", 'a', 'b');
    await Apply("6.0.0");
    Check(ReleaseManifest.Read(store.Manifest).Version == "6.0.0", "identical inputs must not prevent a major upgrade");
    var manual = Directory.CreateDirectory(Path.Combine(store.Backups, "manual")).FullName;
    var manualLocal = Directory.CreateDirectory(Path.Combine(store.Backups, "8.0.0-local-manual")).FullName;
    var manualKeep = Directory.CreateDirectory(Path.Combine(store.Backups, "8.0.0-local-01234567-keep")).FullName;
    foreach (var keep in new[] { manual, manualLocal, manualKeep })
        Directory.SetLastWriteTimeUtc(keep, DateTime.UnixEpoch);
    foreach (var (id, host) in new[] { ('a', 'a'), ('b', 'b'), ('c', 'c') })
    {
        Assets("8.0.0", host, 'b', new string(id, 40));
        Check(await command.Parse(["--store", store.Root, "update", "8.0.0", "--from", assets]).InvokeAsync() == 0 &&
            ReleaseManifest.Read(store.Manifest).Source.Commit == new string(id, 40), "explicit local update installs the requested commit");
        Sql(writer, $"INSERT INTO _progress VALUES ('{id}','123')");
    }
    // Identical component inputs with only a newer commit hash are treated as up to date.
    Assets("8.0.0", 'c', 'b', new string('d', 40));
    Check(await command.Parse(["--store", store.Root, "update", "8.0.0", "--from", assets]).InvokeAsync() == 0 &&
        ReleaseManifest.Read(store.Manifest).Source.Commit == new string('c', 40),
        "same-version local update skips when component identities match");
    Check(Directory.GetDirectories(store.Backups).Select(Path.GetFileName).Order()
            .SequenceEqual(["8.0.0-local-01234567-keep", "8.0.0-local-aaaaaaaa", "8.0.0-local-bbbbbbbb", "8.0.0-local-manual", "manual"]) &&
        Snapshot("8.0.0-local-aaaaaaaa", "codex", databaseId) == "first,second,third,a" &&
        Snapshot("8.0.0-local-bbbbbbbb", "codex", databaseId) == "first,second,third,a,b",
        "same-version updates preserve the last two local commits and leave manual backups alone");
    File.Delete(otherStream);
    using var exported = new StringWriter();
    Check(StoreExport.Write(store.Root, Under("export after update"), exported) == 0, "export after update");
    using var json = JsonDocument.Parse(exported.ToString());
    Check(json.RootElement.GetProperty("segments").EnumerateArray().Single().GetProperty("stream_id").GetString() == databaseId,
        "export only reads observations, excluding all backup databases");
    Console.WriteLine("PASS: local updates, up-to-date shortcut, hash refusals, backups, pruning, downgrade and export");

    Task Apply(string? version) => UpdateCommand.Run(prod, version, assets, platform, output, default);
    string Asset(string version, string extension) => Path.Combine(assets, $"orisumi-{version}-{Platforms.CurrentRid}.{extension}");

    void Assets(string version, char hostId, char collectorId, string? commit = null)
    {
        var directory = Package("update-release-" + version + commit, prod, version,
            ("host", hostId, ""), ("codex", collectorId, "capture"), ("browser", 'e', "capture"));
        var release = ReleaseManifest.Read(Path.Combine(directory, ReleaseManifest.FileName));
        if (commit is not null)
        {
            release = release with { Source = release.Source with { Commit = commit } };
            release.Write(Path.Combine(directory, ReleaseManifest.FileName));
        }
        var path = Asset(version, "tar.zst");
        ReleaseBuild.Pack(directory, path, default);
        (release with { Package = new(Path.GetFileName(path), ReleaseManifest.HashFile(path)) }).Write(Asset(version, "json"));
    }

    async Task FirstUpdate()
    {
        var root = Under("first production install");
        using var log = new StringWriter();
        var desktop = new DesktopServices(_ => new MemoryJobs(), _ => new FixtureInstallation(new MemoryJobs(), log));
        var extractedHost = Path.GetDirectoryName(Store.HostExecutableIn(Under("update-release-5.0.1/host")))!;
        var cli = Commands.Create(desktop, log, extractedHost, root);
        var config = new InvocationConfiguration { EnableDefaultExceptionHandler = false };
        string[] update = ["update", "5.0.1", "--from", assets];
        var missing = Under("explicit missing store");
        Check(await cli.Parse(["--store", missing, .. update]).InvokeAsync(config) != 0 && !Directory.Exists(root) && !Directory.Exists(missing),
            "an explicit missing store is refused and never bootstraps production");
        Check(await cli.Parse(update).InvokeAsync(config) == 0, "update from an unpacked host succeeds");
        var instance = Instance.Open(root);
        var extension = ChromeExtension.DirectoryFor(instance);
        Check(instance.Name == "prod" && ReleaseManifest.Read(instance.Store.Manifest).Version == "5.0.1" &&
            log.ToString().Contains($"Load unpacked Chrome extension: {extension}") &&
            log.ToString().Contains($"Expected Chrome extension ID: {ChromeExtension.Id(extension)}"),
            "first update creates prod and prints the installed extension path and ID");

        var nested = Commands.Create(desktop, log, Path.GetDirectoryName(dev.Store.HostExecutable), root);
        await ExpectAsync<ArgumentException>(() => nested.Parse(update).InvokeAsync(config), "prod");
    }

    static string DatabaseHash(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    string? Snapshot(string version, string source, string id)
    {
        var path = new Store(Path.Combine(store.Backups, version)).LatestSegments("facts", source, id).Single().Path;
        Check(File.Exists(path), $"missing backup {path}");
        using var connection = Open(path);
        Check(Sql(connection, "PRAGMA journal_mode") is "delete", "a backup is a standalone database");
        return Sql(connection, "SELECT group_concat(scope, ',') FROM (SELECT scope FROM _progress ORDER BY rowid)") as string;
    }

    static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    static object? Sql(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}

async Task DeveloperCommands()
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
    Directory.CreateDirectory(Path.Combine(testCheckout, "Tests"));
    File.WriteAllText(Path.Combine(testCheckout, "Tests/WindowsPathChecks.cs"), "return 0;");
    foreach (var args in new string[][] { ["--local", "--plan"], ["--verify", "--local"], ["--out", "output"] })
        Check((await InvokeDev(["release", .. args])).Code == 2, "reject incompatible release options");
    Directory.CreateDirectory(Path.Combine(testCheckout, "Collectors"));
    var aot = await InvokeDev("check", "AOT", "--dev-store", prod.Root);
    Check(aot.Code == 1 && aot.Output.Contains("当前为 prod"), "check forwards the selected dev store to dev aot");
    var unknown = await InvokeDev("check", "WindowsPath", "pLaT");
    Check(unknown.Code == 2 && unknown.Output == "" && unknown.Error.Contains("pLaT") && unknown.Error.Contains("WindowsPath"),
        "unknown check names reject the whole request and list available checks");
    var selected = await InvokeDev("check", "windowspath", "Platform", "WindowsPath");
    Check(selected.Code == 1 && selected.Output.StartsWith("FAIL Platform (") &&
        selected.Output.Contains("PASS WindowsPath (") && selected.Output.TrimEnd().Split('\n')[^1].StartsWith("1/2 passed, failed: Platform ("),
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
    await jobs.Set("browser", new JobSpec(["capture"], store.Root, "out", "err"), default);
    await DevInstance.Reset(store.Root, _ => jobs, default);
    Check(File.Exists(store.HostExecutable) && Instance.Open(store.Root).Name == "dev" && jobs.Jobs["browser"].Spec is null &&
        new[] { store.FactsRoot, store.ReadingsRoot, store.DerivedRoot, store.State, store.Logs }.All(directory => !Directory.Exists(directory)) &&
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

string Package(string directory, Instance instance, string? release, params (string Name, char Id, string Argument)[] programs)
{
    var path = Directory.CreateDirectory(Under(directory)).FullName;
    var components = new Dictionary<string, ReleaseComponent>(StringComparer.Ordinal);
    foreach (var (name, id, argument) in programs)
    {
        var component = ReleaseManifest.ComponentDirectory(path, name);
        var identity = new string(id, 40);

        var executable = name == "host" ? Store.HostExecutableIn(component)
            : Path.Combine(component, ProgramDescription.ExecutableName(name, Platforms.CurrentRid));
        program.Describe(executable, name, identity, name == "host" ? null : [argument]);
        if (name == "browser")
        {
            var extension = Directory.CreateDirectory(Path.Combine(component, "extension"));
            File.WriteAllText(Path.Combine(extension.FullName, "manifest.json"), """{"name":"Browser"}""");
        }
        components.Add(name, new(identity, ReleaseManifest.HashFiles(component)));
    }
    new ReleaseManifest(release, instance.Name, Platforms.CurrentRid,
        new("0123456789abcdef0123456789abcdef01234567", "work", false), components) { Channel = release is null ? "dev" : "local" }
        .Write(Path.Combine(path, ReleaseManifest.FileName));
    return path;
}

string Under(string path) => Path.Combine(temp.FullName, path);

static void Expect<T>(Action action, string? message = null) where T : Exception
{
    try { action(); }
    catch (T error) when (message is null || error.Message.Contains(message)) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static async Task ExpectAsync<T>(Func<Task> action, string? message = null) where T : Exception
{
    try { await action(); }
    catch (T error) when (message is null || error.Message.Contains(message)) { return; }
    throw new Exception($"Expected {typeof(T).Name} ({message})");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

sealed class FixtureHost(CommandProcess run) : IHostBuilder
{
    public CommandProcess Run => run;
    public Task Compile(NativeBuild build, string checkout, string directory, CancellationToken token) =>
        build.PublishAot(Repository.CliProject, Path.GetDirectoryName(Store.HostExecutableIn(directory))!);

    public Task Complete(string checkout, string directory, string instance, string? version, CancellationToken token)
    {
        var numeric = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Store.HostExecutableIn(directory))!, "version"));
        if (numeric != (version ?? "0.0.0")) throw new Exception("wrong host file version");
        using var signature = new StreamWriter(File.Open(Path.Combine(directory, "signature"), FileMode.CreateNew));
        signature.Write(instance);
        return Task.CompletedTask;
    }
}

sealed class FixtureAppTask(ScheduledTaskState? previous) : IWindowsScheduledTask
{
    public string Name => "App";
    public ScheduledTaskState? State { get; private set; } = previous;
    public int Starts { get; private set; }
    public int Stops { get; private set; }
    public ScheduledTaskState? Query(CancellationToken token) => State;
    public void Register(string? xml, CancellationToken token) => State = new(xml ?? "new", State?.Active == true);
    public void Start(CancellationToken token) { Starts++; State = State! with { Active = true }; }
    public void End(CancellationToken token) { Stops++; State = State! with { Active = false }; }
    public void Delete(CancellationToken token) => State = null;
}

sealed class FixtureInstallation(ICollectorJobs? jobs = null, TextWriter? console = null) : IDesktopInstallation, ILoginRegistration
{
    // The fixture host cannot install, so `install` runs in this process.
    public List<string> Installers { get; } = [];
    public int InstallCode { get; set; }
    public List<string> StatusHosts { get; } = [];
    public int StatusCode { get; set; }

    public string HostExecutable(string directory) => Store.HostExecutableIn(directory);
    public CommandProcess RunHost => async (executable, arguments, output, token) =>
    {
        if (arguments is ["--store", var store, "capture", "status"])
        {
            StatusHosts.Add(executable);
            if (StatusCode == 0) output!.WriteLine($"status {ReleaseManifest.Read(Instance.Open(store).Store.Manifest).Version}");
            return StatusCode;
        }
        if (arguments is not ["--store", var root, "install", var release])
            return await RunProcess.RunCommand(executable, arguments, output, token);
        Installers.Add(executable);
        if (InstallCode == 0) await InstallCommand.Run(Instance.Open(root), release, jobs!, this, console ?? TextWriter.Null, token);
        return InstallCode;
    };
    public Task VerifyHost(string directory, bool requireReleaseCertificate, CancellationToken token) => Task.CompletedTask;
    public Task<ILoginRegistration> PrepareLogin(CancellationToken token) => Task.FromResult<ILoginRegistration>(this);
    public Task Apply(CancellationToken token) => Task.CompletedTask;
    public Task Restore(CancellationToken token) => Task.CompletedTask;
    public void LinkCommand() { }

    public Action ActivateDirectory(string staged, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var replace = Directory.Exists(destination);
        var previous = staged + ".old";
        if (replace) Directory.Move(destination, previous);
        Directory.Move(staged, destination);
        if (replace) Directory.Move(previous, staged);
        return () =>
        {
            Directory.Move(destination, previous);
            if (replace) Directory.Move(staged, destination);
            Directory.Move(previous, staged);
        };
    }
}
