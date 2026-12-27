using Orisumi.Core;
using Orisumi.Dev;

internal sealed partial class InstanceChecks
{
    private async Task<string> Identity()
    {
        var source = DirectoryPaths.Resolve(Directory.CreateDirectory(Under("fixture checkout")).FullName);
        const string browser = "Collectors/Browser/Orisumi.Collectors.Browser.csproj";
        const string project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""";
        Write(Repository.DevProject, "<Project />");
        Write("Directory.Build.props", "<Project />");
        Write("Collectors/Directory.Build.props", "<Project />");
        foreach (var path in new[] { Repository.CliProject, browser, "Collectors/Codex/Orisumi.Collectors.Codex.csproj",
            "Shared/Capture/Capture.csproj", "Shared/Core/Core.csproj", "Shared/Desktop/Desktop.csproj" })
            Write(path, project);
        Write("Shared/Desktop/Installation.cs", "initial installation");
        Write("Collectors/Browser/Platforms/MacOS/Browser.cs", "Mac browser");
        Write("Collectors/Browser/Platforms/Windows/Browser.cs", "Windows browser");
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
        Write(".gitignore", "/Collectors/Browser/ignored\nbin/\nobj/\n.build/\n");
        await Git("init", "-q");
        await Git("add", "-A");

        var index = Path.Combine(source, ".git", "index");
        var originalIndex = File.ReadAllBytes(index);
        var otherRid = Platforms.Current == "macos" ? "win-x64" : "osx-arm64";
        var macHost = await Id("osx-arm64");
        var windowsHost = await Id("win-x64");
        var android = await Id(ReleasePlan.Android);
        var sync = await Id("linux-arm64");
        foreach (var path in new[] { Repository.CoreTests, Repository.DevTests, Repository.VizTests, Repository.WindowsAppTests })
            Write(path, project);
        Check(macHost == await Id("osx-arm64") && windowsHost == await Id("win-x64") &&
            android == await Id(ReleasePlan.Android) && sync == await Id("linux-arm64") &&
            (await Git(["ls-files", "--others", "--", .. BuildInputs.Viz])).Length == 0,
            "test projects do not affect desktop, Android, sync or Viz inputs");
        Write("Shared/Desktop/Installation.cs", "updated installation");
        Check(await Id("osx-arm64") != macHost && await Id("win-x64") != windowsHost,
            "desktop installation changes both desktop identities");
        macHost = await Id("osx-arm64");
        windowsHost = await Id("win-x64");
        var linux = await Id("linux-arm64");
        Write("Viz/Sync/Program.cs", "sync");
        Check(await Id("linux-arm64") != linux, "the Linux sync executable participates in its own identity");
        linux = await Id("linux-arm64");
        Write("Viz/Server/Program.cs", "independent service");
        Write("Viz/src/main.tsx", "frontend");
        Check(await Id("osx-arm64") == macHost && await Id("win-x64") == windowsHost && await Id("linux-arm64") == linux,
            "Viz service and frontend are independent of both desktop hosts");
        Write("Host/Platforms/MacOS/App/App.swift", "updated mac app");
        Check(await Id("osx-arm64") != macHost && await Id("win-x64") == windowsHost,
            "the Swift app contributes only to the macOS host identity");
        macHost = await Id("osx-arm64");
        Write("Host/Platforms/Windows/Supervisor/Program.cs", "updated Windows supervisor");
        Check(await Id("win-x64") != windowsHost && await Id("osx-arm64") == macHost,
            "the Windows supervisor contributes only to the Windows host identity");
        windowsHost = await Id("win-x64");
        Write("Host/Platforms/Windows/App/Icon/AppIcon.png", "updated tray icon");
        Check(await Id("win-x64") != windowsHost && await Id("osx-arm64") == macHost,
            "the tray app contributes only to the Windows host identity");
        windowsHost = await Id("win-x64");
        Write("Host/Platforms/Windows/App/Window/MainWindow.cs", "updated window");
        Check(await Id("win-x64") != windowsHost && await Id("osx-arm64") == macHost,
            "the window contributes only to the Windows host identity");
        var initial = await Id();
        var otherIdentity = await Id(otherRid);
        var otherPlatform = Platforms.Current == "macos" ? "Windows" : "MacOS";
        Write($"Collectors/Browser/Platforms/{otherPlatform}/Browser.cs", "changed other platform");
        Check(await Id() == initial && await Id(otherRid) != otherIdentity,
            "only the target platform implementation contributes to a package identity");
        Check(ReleaseVersion.AssetPrefix(new Version(5, 0, 0), "win-x64") == "orisumi-5.0.0-win-x64" &&
            !Platforms.Collectors("win-x64").Contains("macos"), "artifact names and eligible sources use the requested RID");

        Write("Collectors/Browser/ignored", "ignored");
        Check(initial == await Id(), "ignored untracked input does not change the identity");
        Write("Collectors/Browser/Program.cs", "dirty browser");
        Check(initial != await Id(), "unstaged input changes the identity");
        Write("Collectors/Browser/Program.cs", "browser");
        Write("Collectors/Browser/untracked.txt", "untracked");
        var untracked = await Id();
        Check(untracked != initial, "untracked input changes the identity");
        foreach (var path in new[] { "Collectors/Browser/Extension/test/test.mjs", "Collectors/Browser/Tests/test.cs",
            "Shared/Core/Tests/test.cs" })
            File.AppendAllText(Path.Combine(source, path), " changed");
        Check(await Id() == untracked, "test directories are excluded");
        Write("Collectors/Codex/Program.cs", "changed codex");
        Check(await Id() != untracked, "another collector changes the same package identity");
        untracked = await Id();

        Write("Shared/Core/Core.csproj", project + "\n<!-- referenced -->");
        var referenced = await Id();
        Check(referenced != untracked, "shared project files count");
        Write("Directory.Build.props", "<Project /><!-- props -->");
        var beforeCommit = await Id();
        Check(beforeCommit != referenced, "root Directory.Build.props counts");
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
        Console.WriteLine("PASS: worktree identity, desktop and Linux inputs, props, exclusions, clean tree and unchanged index");
        return source;

        Task<string> Id(string rid = Platforms.CurrentRid) => BuildInputs.Identity(source, rid, default);
        Task<string> Git(params string[] args) => Repository.Query("git", source, default, args);
        void Write(string name, string content)
        {
            var path = Path.Combine(source, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }
}
