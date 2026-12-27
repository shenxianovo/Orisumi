using System.CommandLine;
using System.ComponentModel;
using System.Formats.Tar;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orisumi.Core;
using Orisumi.Desktop;
using ZstdSharp;

namespace Orisumi.Dev;

internal static class ReleaseCommand
{
    private readonly record struct Asset(bool Uploaded, string? Digest);

    internal static Command Create(string rid, IHostBuilder host, string? dotnet = null)
    {
        var version = new Argument<string?>("version") { Arity = ArgumentArity.ZeroOrOne };
        var store = DevInstance.StoreOption("--dev-store");
        var plan = new Option<bool>("--plan") { Description = "列出工作树需要发布的平台。" };
        var verify = new Option<bool>("--verify") { Description = "仅在目标平台有变化时部署开发版并检查，不发布。" };
        var android = new Option<bool>("--android") { Description = "目标为 Android，默认目标为本机桌面平台。" };
        var local = new Option<bool>("--local") { Description = "用当前工作树构建本地生产包，不发布。" };
        var noUpload = new Option<bool>("--no-upload") { Description = "完成正式发布校验和打包，暂不创建发布或上传文件。" };
        var destination = new Option<string?>("--out") { Description = "本地构建输出目录，默认 bin/local。" };
        var command = new Command("release", "按平台构建本地生产包或发布正式版。")
            { version, store, plan, verify, android, local, noUpload, destination };
        command.SetAction(async (result, token) =>
        {
            var checkout = Repository.Require();
            var target = result.GetValue(android) ? ReleasePlan.Android : rid;
            var requested = result.GetValue(version);
            var directory = result.GetValue(destination);
            if (result.GetValue(noUpload) && (result.GetValue(plan) || result.GetValue(verify) || result.GetValue(local)))
                throw new ArgumentException("--no-upload 不能与 --plan、--verify 或 --local 同时使用。");
            if (result.GetValue(local))
            {
                if (result.GetValue(plan) || result.GetValue(verify))
                    throw new ArgumentException("--local 不能与 --plan 或 --verify 同时使用。");
                var number = requested is null ? ReleaseChangelog.Resolve(ReleaseChangelog.Read(checkout), null).Version
                    : ReleaseVersion.Require(requested);
                await BuildLocal(checkout, directory, number, target, dotnet ?? RunProcess.Dotnet, host, token);
                return 0;
            }
            if (directory is not null) throw new ArgumentException("--out 只能与 --local 一起使用。");
            var root = result.GetRequiredValue(store);
            if (result.GetValue(plan) || result.GetValue(verify))
            {
                if (requested is not null || result.GetValue(plan) && (result.GetValue(verify) || result.GetValue(android)))
                    throw new ArgumentException("用法：release --plan 或 release --verify [--android]");
                return await ReleasePlan.Preview(checkout, result.GetValue(verify) ? target : null, root, token);
            }
            await Run(checkout, requested, root, target, dotnet ?? RunProcess.Dotnet, Console.Out, token, host, result.GetValue(noUpload));
            return 0;
        });
        return command;
    }

    private static async Task BuildLocal(string checkout, string? destination, Version version, string rid, string dotnet,
        IHostBuilder host, CancellationToken token)
    {
        var directory = destination is null ? Path.Combine(checkout, "bin", "local") : Path.GetFullPath(destination);
        if (rid == ReleasePlan.Android)
        {
            var built = await AndroidBuild.Build(checkout, version, AndroidBuild.Channel.Local, token);
            var apk = Path.Combine(Directory.CreateDirectory(directory).FullName, ReleaseVersion.AssetPrefix(version, rid) + ".apk");
            File.Copy(built, apk, overwrite: true);
            Console.WriteLine(apk);
            return;
        }

        await BuildPackage(directory, version, rid, token, stage =>
            ReleaseBuild.Build(checkout, stage, "prod", version.ToString(), [], rid, dotnet, token, host, official: false),
            cleanup: destination is null, isolatedStage: true);
        Console.WriteLine(FormatUpdateCommand(version, directory, rid));
    }

    private static async Task<ReleaseManifest> BuildPackage(string local, Version version, string rid, CancellationToken token,
        Func<string, Task<ReleaseManifest>> build, bool cleanup, Func<ReleaseManifest, Task>? verify = null, bool isolatedStage = false)
    {
        // Stage outside the target directory for local builds so custom --out inside the repo never dirties component inputs.
        var staging = isolatedStage
            ? Directory.CreateTempSubdirectory("orisumi-local-")
            : Directory.CreateDirectory(Path.Combine(local, Path.GetRandomFileName()));
        try
        {
            var directory = staging.CreateSubdirectory("release").FullName;
            var built = await build(directory);
            var prefix = ReleaseVersion.AssetPrefix(version, rid);
            var packageName = prefix + ReleaseArchive.Extension;
            var archive = Path.Combine(staging.FullName, packageName);
            var json = Path.Combine(staging.FullName, prefix + ".json");
            ReleaseBuild.Pack(directory, archive, token);
            built = built with { Package = new(packageName, ReleaseManifest.HashFile(archive)) };
            built.Write(json);
            if (verify is not null) await verify(built);

            Directory.CreateDirectory(local);
            ReplaceInto(archive, Path.Combine(local, packageName));
            ReplaceInto(json, Path.Combine(local, prefix + ".json"));
            if (cleanup)
            {
                foreach (var file in Directory.EnumerateFiles(local, "orisumi-*")
                    .OrderByDescending(file => file.EndsWith(".json", StringComparison.Ordinal)))
                {
                    if (TryParseReleaseAssetVersion(Path.GetFileName(file), rid) is { } assetVersion && assetVersion != version)
                        File.Delete(file);
                }
            }
            return built;
        }
        finally { staging.Delete(recursive: true); }

        void ReplaceInto(string sourceFile, string targetFile)
        {
            if (!isolatedStage)
            {
                AtomicFile.Replace(sourceFile, targetFile);
                return;
            }
            var tempTarget = Path.Combine(local, "." + Path.GetFileName(targetFile) + "." + Guid.NewGuid().ToString("N"));
            try
            {
                File.Copy(sourceFile, tempTarget);
                AtomicFile.Replace(tempTarget, targetFile);
            }
            finally { if (File.Exists(tempTarget)) File.Delete(tempTarget); }
        }
    }

    internal static async Task Run(string checkout, string? requested, string devRoot, string rid, string dotnet, TextWriter output,
        CancellationToken token, IHostBuilder host, bool noUpload = false)
    {
        await Git("fetch", "origin", "--tags", "--prune");
        const string main = "refs/remotes/origin/main";
        var commit = (await Git("rev-parse", "HEAD")).Trim();
        if ((await Git("for-each-ref", "--format=%(refname) %(objectname)", main)).Trim() != $"{main} {commit}")
            throw new InvalidDataException("HEAD 必须等于 origin/main。请先推送提交，再发布。");
        if ((await Git("status", "--porcelain", "--", "Tools/Dev")).Length > 0)
            throw new InvalidDataException("Tools/Dev 有未提交的改动，它决定怎么构建和打包。请先提交。");
        var local = Path.Combine(checkout, "bin", "release");

        // Built from the commit in a checkout of its own: others may be editing this one.
        var copy = Path.Combine(DirectoryPaths.Resolve(Path.GetTempPath()), "orisumi-release-" + Path.GetRandomFileName());
        await Git("worktree", "add", "--detach", copy, commit);
        try { await RunIn(copy, local, requested, devRoot, rid, dotnet, output, token, host, noUpload); }
        finally { await Repository.Query("git", checkout, CancellationToken.None, ["worktree", "remove", "--force", copy]); }

        Task<string> Git(params string[] arguments) => Repository.Query("git", checkout, token, arguments);
    }

    private static async Task RunIn(string checkout, string local, string? requested, string devRoot, string rid, string dotnet,
        TextWriter output, CancellationToken token, IHostBuilder host, bool noUpload)
    {
        var source = await ReleaseBuild.Source(checkout, token);
        var entry = ReleaseChangelog.Resolve(ReleaseChangelog.Read(checkout), requested);
        var version = entry.Version;
        var tag = $"v{version}";
        var hasTag = (await Git("tag", "--list", tag)).Trim() == tag;
        if (hasTag && !await TagMatches())
            throw new InvalidDataException(requested is null
                ? $"{ReleaseChangelog.FileName} 顶部版本 {tag} 已指向更早的提交。请先在 {ReleaseChangelog.FileName} 中添加新版本节。"
                : $"标签 {tag} 指向的提交与 HEAD 不同。");

        var previous = (await ReleasePlan.Latest(checkout, token, version)).GetValueOrDefault(rid);
        if (!await ReleasePlan.Changed(checkout, source.Commit, rid, previous, token))
        {
            output.WriteLine($"SKIP {rid} (与 v{previous} 相同)");
            return;
        }
        var prefix = ReleaseVersion.AssetPrefix(version, rid);
        if (rid == ReleasePlan.Android)
        {
            var name = prefix + ".apk";
            if (hasTag && (await ViewAssets())?.GetValueOrDefault(name).Uploaded == true)
            {
                output.WriteLine($"Already published: {tag} {rid}");
                return;
            }
            var built = await AndroidBuild.Build(checkout, version, AndroidBuild.Channel.Release, token);
            if (await ReleaseBuild.Source(checkout, token) != source)
                throw new InvalidDataException("构建改动了源码，请重新运行 release。");
            var apk = Path.Combine(Directory.CreateDirectory(local).FullName, name);
            File.Copy(built, apk, overwrite: true);
            if (noUpload)
            {
                output.WriteLine(apk);
                return;
            }
            var published = await EnsureRelease();
            var remote = published.GetValueOrDefault(name);
            if (!remote.Uploaded)
                await UploadFile(published, apk);
            else if (!string.Equals(remote.Digest, "sha256:" + ReleaseManifest.HashFile(apk), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"发布 {tag} 已有不同的 {name}。");
            output.WriteLine(apk);
            return;
        }

        var inputs = await ReleaseBuild.ReadInputs(checkout, [], rid, dotnet, token);
        var (dev, installed) = VerifyDev(inputs.Identities);
        var packageName = prefix + ReleaseArchive.Extension;
        var manifestName = prefix + ".json";
        var package = Path.Combine(local, packageName);
        var manifest = Path.Combine(local, manifestName);
        var release = LocalRelease(manifest, package, version, rid, source, installed);
        if (release is null)
        {
            if (hasTag && (await ViewAssets())?.GetValueOrDefault(manifestName).Uploaded == true)
                throw new InvalidDataException($"发布 {tag} 已有 {rid} 的清单，本地没有可复用的发布包。");
            release = await BuildPackage(local, version, rid, token, directory =>
                ReleaseBuild.Build(checkout, directory, "prod", version.ToString(), [], rid, dotnet, token, host,
                    inputs: inputs, official: true), cleanup: true, verify: VerifyBuild);
            if (noUpload && LocalRelease(manifest, package, version, rid, source, installed) is null)
                throw new InvalidDataException($"本地发布包校验失败：{package}");
        }
        else
        {
            output.WriteLine($"Reusing local release: {package}");
            await WriteDevStatus(dev.Store, installed, output, token, host);
        }

        if (noUpload)
        {
            if (hasTag && await ViewAssets() is { } existing)
                CheckRemoteConflicts(existing);
            output.WriteLine(FormatUpdateCommand(version, local, rid));
            return;
        }
        var assets = await EnsureRelease();
        await Upload(assets);

        async Task VerifyBuild(ReleaseManifest built)
        {
            if (built.Source != source || await ReleaseBuild.Source(checkout, token) != source)
                throw new InvalidDataException("构建改动了源码，请重新运行 release。");
            var (current, verified) = VerifyDev(inputs.Identities);
            await WriteDevStatus(current.Store, verified, output, token, host);
        }

        async Task<Dictionary<string, Asset>> EnsureRelease()
        {
            if (hasTag && await ViewAssets() is { } existing) return existing;
            try
            {
                output.Write(await Gh("release", "create", tag, "--target", source.Commit, "--title", tag, "--notes", entry.Notes));
                await Git("fetch", "origin", "--tags", "--prune");
                if (!await TagMatches())
                    throw new InvalidDataException($"标签 {tag} 指向的提交与 HEAD 不同。");
                return new(StringComparer.Ordinal);
            }
            catch (IOException)
            {
                // Another platform may have created this release while we were building.
                try
                {
                    await Git("fetch", "origin", "--tags", "--prune");
                    if (await TagMatches() && await ViewAssets() is { } created) return created;
                }
                catch (Exception error) when (error is IOException or JsonException) { }
                throw;
            }
        }

        async Task UploadFile(Dictionary<string, Asset> assets, string file)
        {
            output.Write(await Gh(["release", "upload", tag, file, .. assets.ContainsKey(Path.GetFileName(file)) ? new[] { "--clobber" } : []]));
        }

        bool CheckRemoteConflicts(Dictionary<string, Asset> assets)
        {
            var archive = assets.GetValueOrDefault(packageName);
            var pending = !archive.Uploaded || !string.Equals(archive.Digest, "sha256:" + release.Package!.Sha256,
                StringComparison.OrdinalIgnoreCase);
            if (assets.GetValueOrDefault(manifestName) is { Uploaded: true } remote)
            {
                if (pending || !string.Equals(remote.Digest, "sha256:" + ReleaseManifest.HashFile(manifest), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"发布 {tag} 已有 {rid} 的清单，远端清单或发布包与本地不一致。");
            }
            return pending;
        }

        async Task Upload(Dictionary<string, Asset> assets)
        {
            var pending = CheckRemoteConflicts(assets);
            if (assets.GetValueOrDefault(manifestName) is { Uploaded: true })
            {
                output.WriteLine($"Already published: {tag} {rid}");
                return;
            }
            output.WriteLine(FormatUpdateCommand(version, local, rid));
            output.Flush();
            if (pending) await UploadFile(assets, package);
            await UploadFile(assets, manifest);
        }

        async Task<Dictionary<string, Asset>?> ViewAssets()
        {
            string response;
            try { response = await Gh("release", "view", tag, "--json", "assets"); }
            catch (IOException) { return null; }
            using var json = JsonDocument.Parse(response);
            return json.RootElement.GetProperty("assets").EnumerateArray().ToDictionary(
                asset => asset.GetProperty("name").GetString()!,
                asset => new Asset(ReleaseArchive.Uploaded(asset), asset.TryGetProperty("digest", out var digest) ? digest.GetString() : null),
                StringComparer.Ordinal);
        }

        (Instance Dev, ReleaseManifest Installed) VerifyDev(IReadOnlyDictionary<string, string> identities)
        {
            Instance dev;
            try { dev = DevInstance.Open(devRoot); }
            catch (FileNotFoundException) { throw DevMismatch(identities.Keys.Order(StringComparer.Ordinal)); }
            var installed = ReleaseManifest.ReadInstalled(dev.Store);
            var differences = identities.Keys.Union(installed?.Components.Keys.AsEnumerable() ?? [], StringComparer.Ordinal)
                .Where(name => installed?.Platform != rid ||
                    identities.GetValueOrDefault(name) != installed.Components.GetValueOrDefault(name)?.Identity)
                .Order(StringComparer.Ordinal).ToArray();
            if (differences.Length > 0) throw DevMismatch(differences);
            return (dev, installed!);
        }

        Task<string> Git(params string[] arguments) => Repository.Query("git", checkout, token, arguments);
        Task<string> Gh(params string[] arguments) => Repository.Query("gh", checkout, token, arguments);
        async Task<bool> TagMatches() => (await Git("rev-parse", $"refs/tags/{tag}^{{commit}}")).Trim() == source.Commit;
    }

    internal static string FormatUpdateCommand(Version version, string directory, string rid)
    {
        var quoted = Platforms.Name(rid) == "windows"
            ? "'" + Regex.Replace(directory, "['‘’‚‛]", "$&$&") + "'"
            : "'" + directory.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        return $"orisumi update {version} --from {quoted}";
    }

    private static Version? TryParseReleaseAssetVersion(string filename, string rid)
    {
        const string prefix = "orisumi-";
        if (!filename.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string rest;
        if (filename.EndsWith(ReleaseArchive.Extension, StringComparison.Ordinal)) rest = filename[prefix.Length..^ReleaseArchive.Extension.Length];
        else if (filename.EndsWith(".tar.gz", StringComparison.Ordinal)) rest = filename[prefix.Length..^".tar.gz".Length];
        else if (filename.EndsWith(".json", StringComparison.Ordinal)) rest = filename[prefix.Length..^".json".Length];
        else return null;
        var dash = rest.IndexOf('-');
        if (dash <= 0) return null;
        return rest[(dash + 1)..] == rid ? ReleaseVersion.Parse(rest[..dash]) : null;
    }

    private static ReleaseManifest? LocalRelease(string manifest, string package, Version version, string rid, ReleaseSource source, ReleaseManifest installed)
    {
        if (!File.Exists(manifest) || !File.Exists(package)) return null;
        ReleaseManifest release;
        try
        {
            release = ReleaseManifest.Read(manifest);
            release.VerifyFor("prod", rid);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException) { return null; }

        if (release.Channel != "release" || release.Version != version.ToString() || !release.Components.ContainsKey("host") ||
            release.Source is not { Clean: true } || release.Source.Commit != source.Commit ||
            !installed.HasSameComponents(release) ||
            release.Package?.Name != Path.GetFileName(package)) return null;
        var hash = ReleaseManifest.HashFile(package);
        if (!hash.Equals(release.Package.Sha256, StringComparison.OrdinalIgnoreCase)) return null;
        var packaged = ReadPackagedManifest(package);
        if (packaged is null || !JsonElement.DeepEquals(
                JsonSerializer.SerializeToElement(packaged, ReleaseJson.Default.ReleaseManifest),
                JsonSerializer.SerializeToElement(release with { Package = null }, ReleaseJson.Default.ReleaseManifest)))
            return null;
        return release;
    }

    private static ReleaseManifest? ReadPackagedManifest(string package)
    {
        try
        {
            using var file = File.OpenRead(package);
            using var input = new DecompressionStream(file);
            using var tar = new TarReader(input);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
                var name = entry.Name.Replace('\\', '/');
                if (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
                if (name != ReleaseManifest.FileName || entry.DataStream is null) continue;
                return JsonSerializer.Deserialize(entry.DataStream, ReleaseJson.Default.ReleaseManifest);
            }
            return null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or ZstdException)
        {
            return null;
        }
    }

    private static InvalidDataException DevMismatch(IEnumerable<string> components) =>
        new($"开发实例的组件标识不匹配：{string.Join(", ", components)}。请先运行 orisumi-dev deploy。");

    private static async Task WriteDevStatus(Store store, ReleaseManifest installed, TextWriter output,
        CancellationToken token, IHostBuilder host)
    {
        output.WriteLine($"dev installed_at_utc_ms: {installed.InstalledAtUtcMs?.ToString(CultureInfo.InvariantCulture) ?? "-"}");
        try
        {
            var code = await host.Run(store.HostExecutable, ["--store", store.Root, "capture", "status"], output, token);
            token.ThrowIfCancellationRequested();
            if (code != 0) output.WriteLine($"dev capture status: exit {code}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            output.WriteLine($"dev capture status: {error.Message}");
        }
    }
}
