using System.CommandLine;
using Orisumi.Desktop;
using System.Text.Json;
using Orisumi.Core;
using Orisumi.Capture.Segments;

namespace Orisumi.Cli;

internal static class UpdateCommand
{
    internal static Command Create(Option<string?> store, DesktopServices desktop, TextWriter output, string? baseDirectory,
        string? productionRoot)
    {
        var version = new Argument<string?>("version") { Arity = ArgumentArity.ZeroOrOne };
        var from = new Option<string?>("--from") { Description = "从本地目录读取发布文件。" };
        var command = new Command("update", "将生产实例更新到指定版本或最新版本。") { version, from };
        command.SetAction((result, token) =>
        {
            var instance = result.GetValue(store) is { } root ? Instance.Open(root) :
                Instance.Find(baseDirectory ?? AppContext.BaseDirectory) ?? Instance.Create(productionRoot ?? Instance.ProductionRoot(), "prod");
            return Run(instance, result.GetValue(version), result.GetValue(from), desktop.Installation(instance), output, token);
        });
        return command;
    }

    internal static async Task Run(Instance instance, string? requested, string? from, IDesktopInstallation platform,
        TextWriter output, CancellationToken token)
    {
        if (instance.Name != "prod") throw new ArgumentException("update 只用于 prod 实例。请用 orisumi-dev deploy 更新开发实例。");
        var store = instance.Store;
        SegmentContract.RequireCurrent(store);
        var requestedVersion = requested is null ? null : ReleaseVersion.Require(requested);
        using var client = from is null ? new HttpClient() : null;
        if (client is not null) client.DefaultRequestHeaders.UserAgent.ParseAdd("Orisumi");
        var major = requestedVersion is null && ReleaseManifest.ReadInstalled(store)?.Version is { } installedVersion
            ? ReleaseVersion.Require(installedVersion).Major : (int?)null;
        var version = from is null ? await GitHubVersion(client!, requestedVersion, major, token) :
            requestedVersion ?? LocalVersion(from, major);

        var temporary = Directory.CreateTempSubdirectory("orisumi-update-");
        try
        {
            var prefix = ReleaseVersion.AssetPrefix(version, Platforms.CurrentRid);
            var manifestPath = await GetAsset(prefix + ".json");
            var release = ReleaseManifest.Read(manifestPath);
            release.VerifyFor(instance, Platforms.CurrentRid);
            if (release.Version is null || ReleaseVersion.Parse(release.Version) != version || !release.Components.ContainsKey("host"))
                throw new InvalidDataException($"发布清单与版本 {version} 不符，或缺少宿主组件。");

            if (IsCurrent(release, ReleaseManifest.ReadInstalled(store))) return;

            var packageName = prefix + ReleaseArchive.Extension;
            if (release.Package is not { } package || package.Name != packageName || !package.HasDigest)
                throw new InvalidDataException("发布清单缺少有效的安装包名称或 SHA-256。");
            var archive = await GetAsset(packageName);
            package.Verify(archive);

            var extracted = Directory.CreateDirectory(Path.Combine(temporary.FullName, "release")).FullName;
            await ReleaseArchive.Extract(archive, extracted, token);
            var packaged = ReleaseManifest.Read(Path.Combine(extracted, ReleaseManifest.FileName));
            if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(packaged, ReleaseJson.Default.ReleaseManifest),
                    JsonSerializer.SerializeToElement(release with { Package = null }, ReleaseJson.Default.ReleaseManifest)))
                throw new InvalidDataException("安装包中的清单与发布清单不符。");
            await platform.VerifyHost(ReleaseManifest.ComponentDirectory(extracted, "host"), requireReleaseCertificate: true, token);

            string? previous;
            using var updateLock = Store.WaitLock(store.LockFile("update"));
            using (Store.WaitLock(store.AppLock))
            {
                var installed = ReleaseManifest.ReadInstalled(store);
                if (IsCurrent(release, installed)) return;
                // A first install has no earlier version to go back to.
                previous = installed?.Version;
                if (installed?.Version is not null)
                    Backup(store, installed, platform, token);
            }

            // Each release installs itself, so a fix to the installer already applies to the release that brings it.
            // It writes to this console itself: passing its UTF-8 output through would garble it on a Windows code page.
            // Ctrl-C reaches it directly; canceling here would kill it while it rolls back.
            token.ThrowIfCancellationRequested();
            var host = platform.HostExecutable(ReleaseManifest.ComponentDirectory(extracted, "host"));
            var code = await platform.RunHost(host, ["--store", store.Root, "install", extracted], null, CancellationToken.None);
            if (code != 0)
            {
                token.ThrowIfCancellationRequested();
                throw new IOException($"安装 {version} 失败，退出码 {code}。");
            }
            output.WriteLine(previous is null ? $"Installed {version}." : $"Updated {previous} -> {version}.");
            try
            {
                // As with install, let the host write directly when both processes share stdout.
                var status = await platform.RunHost(store.HostExecutable, ["--store", store.Root, "capture", "status"],
                    output == Console.Out ? null : output, token);
                if (status != 0) output.WriteLine($"capture status 失败，退出码 {status}。");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                output.WriteLine($"capture status 失败：{error.Message}");
            }
        }
        catch (HttpRequestException error)
        {
            throw new IOException($"无法下载发布文件：{error.Message}", error);
        }
        finally { temporary.Delete(recursive: true); }

        bool IsCurrent(ReleaseManifest release, ReleaseManifest? installed)
        {
            // Preserve local builds when the latest published package is older or has the same version.
            var newerOrSame = requestedVersion is null && installed?.Version is { } current &&
                ReleaseVersion.Require(current) >= version;
            var sameBuild = installed?.Version is { } previous && installed.Channel == release.Channel &&
                ReleaseVersion.Require(previous).Major == version.Major && release.HasSameComponents(installed);
            if (!newerOrSame && !sameBuild) return false;
            output.WriteLine($"Orisumi is up to date ({installed?.Version ?? version.ToString()}).");
            return true;
        }

        async Task<string> GetAsset(string name)
        {
            var path = Path.Combine(temporary.FullName, name);
            using var stream = from is not null ? File.OpenRead(Path.Combine(from, name)) :
                await client!.GetStreamAsync($"https://github.com/shenxianovo/Orisumi/releases/download/v{version}/{name}", token);
            await using var file = File.Create(path);
            await stream.CopyToAsync(file, token);
            return path;
        }
    }

    private static async Task<Version> GitHubVersion(HttpClient client, Version? requested, int? major, CancellationToken token)
    {
        var endpoint = requested is null ? "?per_page=100" : $"/tags/v{requested}";
        try
        {
            using var stream = await client.GetStreamAsync($"https://api.github.com/repos/shenxianovo/Orisumi/releases{endpoint}", token);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            return SelectGitHubVersion(json.RootElement, requested, Platforms.CurrentRid, major);
        }
        catch (HttpRequestException error)
        {
            throw new IOException($"无法读取 GitHub Release：{error.Message}", error);
        }
    }

    internal static Version SelectGitHubVersion(JsonElement json, Version? requested, string rid, int? major = null)
    {
        if (requested is not null)
        {
            if (json.GetProperty("tag_name").GetString() != $"v{requested}")
                throw new InvalidDataException($"GitHub Release 的标签与 v{requested} 不符。");
            if (!HasPackage(json, requested)) throw new InvalidDataException($"v{requested} 没有 {rid} 的发布包");
            return requested;
        }

        Version? latest = null;
        foreach (var release in json.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
            var tag = release.GetProperty("tag_name").GetString();
            if (ReleaseVersion.ParseTag(tag) is { } version && (major is null || version.Major == major) &&
                version > latest && HasPackage(release, version)) latest = version;
        }
        return latest ?? throw new InvalidDataException($"找不到含 {rid} 发布包的正式版。");

        bool HasPackage(JsonElement release, Version version) =>
            ReleaseArchive.Complete(ReleaseArchive.UploadedNames(release), ReleaseVersion.AssetPrefix(version, rid));
    }

    private static Version LocalVersion(string directory, int? major)
    {
        const string prefix = "orisumi-";
        var suffix = "-" + Platforms.CurrentRid + ".json";
        return Directory.EnumerateFiles(directory, prefix + "*" + suffix)
            .Where(path => File.Exists(Path.ChangeExtension(path, ReleaseArchive.Extension)))
            .Select(path => Path.GetFileName(path)[prefix.Length..^suffix.Length])
            .Select(ReleaseVersion.Parse).Where(v => major is null || v?.Major == major).Max() ??
            throw new FileNotFoundException($"找不到 {Platforms.CurrentRid} 发布包和清单：{directory}");
    }

    private static bool IsBackup(string name)
    {
        const string localMarker = "-local-";
        var marker = name.IndexOf(localMarker, StringComparison.Ordinal);
        if (marker < 0) return ReleaseVersion.Parse(name) is not null;
        if (ReleaseVersion.Parse(name[..marker]) is null) return false;
        var suffix = name[(marker + localMarker.Length)..];
        if (suffix.Length == 8) return IsLowerHex(suffix);
        return suffix.Length == 23 && suffix[8] == '-' && IsLowerHex(suffix[..8]) && suffix[9..].All(char.IsAsciiDigit);

        static bool IsLowerHex(string value) => value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    }

    private static void Backup(Store store, ReleaseManifest installed, IDesktopInstallation platform, CancellationToken token)
    {
        installed.VerifyFor("prod", Platforms.CurrentRid);
        var root = DirectoryPaths.Resolve(store.Root);
        if (DirectoryPaths.Resolve(store.Backups) != Path.Combine(root, "backups"))
            throw new InvalidDataException($"备份目录是符号链接：{store.Backups}");
        var staging = new Store(Path.Combine(store.Backups, ".backup-" + Guid.NewGuid().ToString("N")));
        try
        {
            StoreExport.Backup(store, staging, token);
            token.ThrowIfCancellationRequested();
            Directory.SetLastWriteTimeUtc(staging.Root, DateTime.UtcNow);
            var destination = Path.Combine(store.Backups, installed.Version!);
            if (installed.Channel == "local")
            {
                var prefix = $"{destination}-local-{installed.Source.Commit[..8]}";
                destination = prefix;
                for (var time = DateTime.UtcNow; Path.Exists(destination); time = time.AddSeconds(1))
                    destination = FormattableString.Invariant($"{prefix}-{time:yyyyMMddHHmmss}");
            }
            if (new DirectoryInfo(destination).LinkTarget is not null)
                throw new InvalidDataException($"备份目录是符号链接：{destination}");
            platform.ActivateDirectory(staging.Root, destination);

            foreach (var old in new DirectoryInfo(store.Backups).EnumerateDirectories()
                .Where(directory => directory.LinkTarget is null && IsBackup(directory.Name))
                .OrderByDescending(directory => directory.FullName == destination)
                .ThenByDescending(directory => directory.LastWriteTimeUtc).ThenByDescending(directory => directory.Name, StringComparer.Ordinal).Skip(2))
                DirectoryPaths.DeleteTreeWithSegments(old);
        }
        finally
        {
            if (Directory.Exists(staging.Root)) DirectoryPaths.DeleteTreeWithSegments(new(staging.Root));
        }
    }
}
