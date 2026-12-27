using System.CommandLine;
using System.Security.Cryptography;
using System.Text.Json;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Dev;

internal sealed partial class InstanceChecks
{
    private void GitHubVersions()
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

    private void Changelog()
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

    private static void ReleaseDecisions()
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
            var plan = decision with { Rid = rid, BuildOnly = local };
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
                Check(plan.Prepare(false, remote) == (local ? Preparation.Build : Preparation.AlreadyPublished) &&
                    plan.Prepare(true, remote) == Preparation.ReuseLocal &&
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

    private async Task Release(string source, string fixture, string dotnet, Instance dev, IHostBuilder host, MemoryJobs jobs)
    {
        var commands = new RootCommand();
        DevPlatform.AddCommands(commands);
        Check(commands.Subcommands.Any(command => command.Name == "release"), "release is registered on the current platform");
        var rid = Platforms.CurrentRid;
        var remote = Directory.CreateDirectory(Path.Combine(fixture, "remote")).FullName;
        FixtureProgram.Tool(fixture, "gh");
        var installed = ReleaseManifest.Read(dev.Store.Manifest);
        using var output = new StringWriter();
        // Exercise the actual option parser before this checkout even has an origin or changelog.
        var custom = Directory.CreateDirectory(Under("custom packages")).FullName;
        var older = $"orisumi-7.0.0-{rid}.json";
        File.WriteAllText(Path.Combine(custom, older), "keep");
        var missing = Under("absent dev");
        var cli = new RootCommand { ReleaseCommand.Create(rid, host, dotnet), DevCommand.Create() };
        var config = new InvocationConfiguration { EnableDefaultExceptionHandler = false };
        var previousDirectory = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = source;
            File.WriteAllText("Orisumi.slnx", "<Solution />");
            foreach (string[] invalid in new string[][]
            {
                ["release"], ["release", "6.0.0"], ["release", "--local"], ["release", "--plan"], ["release", "--verify"],
                ["release", "--no-upload"], ["release", "plan", "--android"], ["release", "verify", "6.0.0"],
                ["release", "build", "--no-upload"], ["release", "publish", "--local"], ["release", "publish", "--out", custom],
                ["dev", "android", "--release"],
            })
                Check(cli.Parse(invalid).Errors.Count > 0, $"accepted {string.Join(' ', invalid)}");
            Check(cli.Parse(["dev", "android"]).Errors.Count == 0 &&
                cli.Parse(["dev", "android", "download", "6.0.0"]).Errors.Count == 0, "Android dev and download commands");
            var sourceState = await ReleaseBuild.Source(source, default);
            Check(await cli.Parse(["release", "build", "--local", "8.0.0", "--out", custom, "--dev-store", missing]).InvokeAsync(config) == 0,
                "build a local package without a remote or dev store");
            var prefix = $"orisumi-8.0.0-{rid}";
            var built = ReleaseManifest.Read(Path.Combine(custom, prefix + ".json"));
            Check(built is { Channel: "local", Instance: "prod", Version: "8.0.0", Source.Clean: false } &&
                built.Source == sourceState && built.HasSameBuild(installed) &&
                built.Package == new ReleasePackage(prefix + ".tar.zst", ReleaseManifest.HashFile(Path.Combine(custom, prefix + ".tar.zst"))) &&
                File.Exists(Path.Combine(custom, older)) && !Directory.Exists(missing) && Events().Length == 0,
                "local builds include all package files, record dirty sources and preserve older custom output");
            File.WriteAllText(ReleaseChangelog.FileName, "# Changelog\n\n## [7.1.0]\n\n- local\n");
            var officialDir = Directory.CreateDirectory("bin/release").FullName;
            var officialSentinel = Path.Combine(officialDir, $"orisumi-7.1.0-{rid}.json");
            File.WriteAllText(officialSentinel, "official-release-untouched");
            var defaults = Directory.CreateDirectory("bin/local").FullName;
            File.WriteAllText(Path.Combine(defaults, older), "obsolete");
            Check(await cli.Parse(["release", "build", "--local"]).InvokeAsync(config) == 0 &&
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
            "commit", "-m", "tested package inputs");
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
        Expect<InvalidDataException>(() => decision.RequireDev(new string('0', 40), installed), "构建标识不匹配");
        Expect<InvalidDataException>(() => decision.RequireDev(installed.Identity, null), "构建标识不匹配");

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
        await Run("6.0.0", buildOnly: true);
        Check(File.Exists(unfinished) && (await Git("worktree", "list", "--porcelain")).Split("worktree ").Length == 2,
            "release builds the pushed commit in a checkout of its own, leaves unfinished work alone and cleans up");
        File.Delete(unfinished);
        var updateCommand = ReleaseCommand.FormatUpdateCommand(new Version(6, 0, 0), local, rid);
        var staged = ReleaseManifest.Read(localManifest);
        Check(Builds() == builds + 1 && staged.Channel == "release" && staged.HasSameBuild(installed) &&
            staged.Package?.Sha256 == ReleaseManifest.HashFile(localPackage) && Events().Length == 0,
            "release build writes both assets locally without uploading");
        Check(output.ToString().Contains($"dev installedAtUtcMs: {installed.InstalledAtUtcMs}") &&
            output.ToString().Contains("dev health attention") && output.ToString().Contains("exit 19") &&
            output.ToString().Contains(updateCommand),
            "release prints dev health and the local update command");
        await Git("tag", "v6.0.0");
        await Run("v6.0.0");
        Check(Builds() == builds + 1 && output.ToString().Contains("Reusing local release") &&
            output.ToString().Contains("dev health attention") && ReleaseManifest.HashFile(remotePackage) == staged.Package!.Sha256,
            "upload the verified release build package without rebuilding");
        Check(Events().SequenceEqual(["assets v6.0.0", "create v6.0.0", $"upload v6.0.0 {package}", $"upload v6.0.0 {manifest}"]),
            "create an empty release, then upload the package before the manifest without clobber on first upload");
        var first = ReadAssets("v6.0.0");
        Check(first.Version == "6.0.0" && first.Channel == "release" && first.DisplayVersion() == "6.0.0" &&
            first.Instance == "prod" && first.Source.Branch is null && first.HasSameBuild(installed) &&
            File.ReadAllText(Path.Combine(published, "notes")) == "- 首个受控正式发布。",
            "detached HEAD publishes prod with only the selected changelog notes");
        await Invoke("plan");
        Check(output.ToString().Contains($"SKIP {rid}") && output.ToString().Contains("BUILD android-arm64"), "plan lists all platforms");
        await Invoke("verify", "--dev-store", missing);
        Check(output.ToString().Trim() == $"SKIP {rid} (对比 v6.0.0)" && !Directory.Exists(missing), "unchanged desktop skips deployment");
        await AndroidRelease();
        await Invoke("verify", "--android");
        Check(output.ToString().Trim() == "SKIP android-arm64 (对比 v6.0.0)", "unchanged Android skips verification");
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
            first with { Identity = new string('0', 40) },
            first with { Channel = "local" },
            first with { Version = "6.0.1" },
            first with { Package = first.Package with { Name = "another.tar.zst" } },
        })
        {
            Check(!decision.CanReuse(invalid, first.Source, installed), "reject local metadata before reading the archive");
            invalid.Write(localManifest);
            RefuseInvalidLocal();
        }
        var tamperedFiles = new Dictionary<string, string>(first.Files) { ["host/tampered"] = new string('a', 64) };
        (first with { Files = tamperedFiles }).Write(localManifest);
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
            await ExpectAsync<InvalidDataException>(() => Run("6.0.0", buildOnly: true), $"已有 {rid} 的清单");
            Check(!output.ToString().Contains("orisumi update") && Builds() == builds,
                "end-to-end release build refuses a conflicting remote manifest without rebuilding or printing update");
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
        await Targets("Viz/Sync/Program.cs");
        await Targets("Shared/Core/Platforms/Linux/Platforms.cs");
        await Targets("Shared/Core/Tests/New.cs");
        Console.WriteLine("PASS: local release reuse, offline update, parallel creation and resumable uploads");

        async Task AndroidRelease()
        {
            const string name = "orisumi-6.0.0-android-arm64.apk";
            var apk = Path.Combine(local, name);
            var sdk = Environment.GetEnvironmentVariable("ANDROID_HOME");
            var java = Environment.GetEnvironmentVariable("JAVA_HOME");
            try
            {
                Environment.SetEnvironmentVariable("ANDROID_HOME", fixture);
                Environment.SetEnvironmentVariable("JAVA_HOME", fixture);
                await Invoke("build", "6.0.0", "--android", "--local", "--out", custom);
                Check(File.ReadAllText(Path.Combine(custom, name)).StartsWith("6.0.0-local.") && !File.Exists(apk), "local APK");
                await Invoke("build", "6.0.0", "--android");
                Check(File.ReadAllText(apk) == "6.0.0" && !File.Exists(Path.Combine(published, name)), "official APK without uploading");
                Check(AndroidBuild.CachedDigest(apk, "wrong") is null, "APK cache is bound to the commit");
                File.AppendAllText(apk, "tampered");
                Check(AndroidBuild.CachedDigest(apk, first.Source.Commit) is null, "APK digest mismatch");
                await Invoke("publish", "6.0.0", "--android");
                Check(File.ReadAllText(Path.Combine(published, name)) == "6.0.0", "rebuild damaged APK before publishing");
                var start = Events().Length;
                await Invoke("publish", "6.0.0", "--android");
                Check(output.ToString().Contains("Reusing local release") && Events().Skip(start).SequenceEqual(["assets v6.0.0"]),
                    "reuse verified APK and compare uploaded digest");
                File.Delete(apk);
                File.Delete(apk + ".build");
            }
            finally
            {
                Environment.SetEnvironmentVariable("ANDROID_HOME", sdk);
                Environment.SetEnvironmentVariable("JAVA_HOME", java);
            }
        }

        int Builds() => Directory.GetFiles(fixture, "published-*").Length;
        Task Run(string? version, bool buildOnly = false) =>
            Invoke([buildOnly ? "build" : "publish", .. version is null ? Array.Empty<string>() : new[] { version }, "--dev-store", dev.Store.Root]);

        async Task Invoke(params string[] arguments)
        {
            var original = Console.Out;
            try
            {
                Environment.CurrentDirectory = source;
                Console.SetOut(output);
                output.GetStringBuilder().Clear();
                Check(await cli.Parse(["release", .. arguments]).InvokeAsync(config) == 0, string.Join(' ', arguments));
            }
            finally
            {
                Console.SetOut(original);
                Environment.CurrentDirectory = previousDirectory;
            }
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
            await Deploy.Run(source, dev.Store.Root, rid, dotnet, _ => jobs, host, output, default);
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
            Check(packaged is not null && packaged.Package is null && packaged.HasSameBuild(release), "package includes the release directory manifest");
            Check(sqliteCopies == 1 && sqliteLinks == 0, "package stores identical SQLite binaries once");
            Check(extensionWorker == $"worker-{release.Identity}.js", "the packaged extension reports the browser package identity");
            return release;
        }
    }
}
