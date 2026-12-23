using System.CommandLine;
using System.ComponentModel;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class ReleaseCommand
{
    internal static Command Create(string rid, IHostBuilder host)
    {
        var version = new Argument<string?>("version") { Arity = ArgumentArity.ZeroOrOne };
        var store = DevInstance.StoreOption("--dev-store");
        var command = new Command("release", "构建并发布已在开发实例验证的版本。") { version, store };
        command.SetAction((result, token) => Run(Repository.Require(), result.GetValue(version), result.GetRequiredValue(store),
            rid, RunProcess.Dotnet, Console.Out, token, host));
        return command;
    }

    internal static async Task Run(string checkout, string? requested, string devRoot, string rid, string dotnet, TextWriter output,
        CancellationToken token, IHostBuilder host)
    {
        var source = await ReleaseBuild.Source(checkout, token);
        if (!source.Clean) throw new InvalidDataException("工作树有未提交的改动。");
        await Git("fetch", "origin", "--tags", "--prune");
        const string main = "refs/remotes/origin/main";
        if ((await Git("for-each-ref", "--format=%(refname) %(objectname)", main)).Trim() != $"{main} {source.Commit}")
            throw new InvalidDataException("HEAD 必须等于 origin/main。请先推送提交，再发布。");

        var entry = ReleaseChangelog.Resolve(ReleaseChangelog.Read(checkout), requested);
        var version = entry.Version;
        var tag = $"v{version}";
        var hasTag = (await Git("tag", "--list", tag)).Trim() == tag;
        if (hasTag && !await TagMatches())
            throw new InvalidDataException(requested is null
                ? $"{ReleaseChangelog.FileName} 顶部版本 {tag} 已指向更早的提交。请先在 {ReleaseChangelog.FileName} 中添加新版本节。"
                : $"标签 {tag} 指向的提交与 HEAD 不同。");

        var inputs = await ReleaseBuild.ReadInputs(checkout, [], rid, dotnet, token);
        var (dev, installed) = VerifyDev(inputs.Identities);
        var local = Path.Combine(source.Checkout, "bin", "release");
        var prefix = ReleaseVersion.AssetPrefix(version, rid);
        var packageName = prefix + ".tar.gz";
        var manifestName = prefix + ".json";
        var package = Path.Combine(local, packageName);
        var manifest = Path.Combine(local, manifestName);
        var release = LocalRelease(manifest, package, version, rid, source, installed);
        if (release is null)
        {
            if (hasTag && (await ViewAssets())?.ContainsKey(manifestName) == true)
                throw new InvalidDataException($"发布 {tag} 已有 {rid} 的清单，本地没有可复用的发布包。");
            release = await BuildPackage();
        }
        else
        {
            output.WriteLine($"Reusing local release: {package}");
            await WriteDevStatus(dev.Store, installed, output, token, host);
        }

        var assets = await EnsureRelease();
        await Upload(assets);

        async Task<ReleaseManifest> BuildPackage()
        {
            // Stage on the same volume so the package and then its completion marker can be renamed atomically.
            var temporary = Directory.CreateDirectory(Path.Combine(local, Path.GetRandomFileName()));
            try
            {
                var directory = temporary.CreateSubdirectory("release").FullName;
                var built = await ReleaseBuild.Build(checkout, directory, "prod", version.ToString(), [], rid, dotnet, token, host,
                    inputs: inputs);
                if (rid == "osx-arm64")
                {
                    var site = temporary.CreateSubdirectory("viz").FullName;
                    await PublishViz(site);
                    var viz = await Pack(site, ReleaseVersion.VizAsset(version));
                    built = built with { Viz = viz };
                    built.Write(Path.Combine(directory, ReleaseManifest.FileName));
                }
                var archive = Path.Combine(temporary.FullName, packageName);
                var json = Path.Combine(temporary.FullName, manifestName);
                built = built with { Package = await Pack(directory, packageName) };
                built.Write(json);

                if (built.Source != source || await ReleaseBuild.Source(checkout, token) != source)
                    throw new InvalidDataException("构建期间工作树或 HEAD 发生变化，请重新运行 release。");
                var (current, verified) = VerifyDev(inputs.Identities);
                await WriteDevStatus(current.Store, verified, output, token, host);

                if (built.Viz is { } extra)
                    AtomicFile.Replace(Path.Combine(temporary.FullName, extra.Name), Path.Combine(local, extra.Name));
                AtomicFile.Replace(archive, package);
                AtomicFile.Replace(json, manifest);
                foreach (var file in Directory.EnumerateFiles(local, "orisumi-*")
                    .OrderByDescending(file => file.EndsWith(".json", StringComparison.Ordinal)))
                {
                    if (TryParseReleaseAssetVersion(Path.GetFileName(file)) is { } assetVersion && assetVersion != version)
                        File.Delete(file);
                }
                return built;
            }
            finally { temporary.Delete(recursive: true); }

            async Task<ReleasePackage> Pack(string directory, string name)
            {
                var path = Path.Combine(temporary.FullName, name);
                await Repository.Query("tar", checkout, token, ["-czf", path, "-C", directory, "."],
                    environment: new Dictionary<string, string> { ["COPYFILE_DISABLE"] = "1" });
                return new(name, ReleaseManifest.HashFile(path));
            }
        }

        async Task PublishViz(string site)
        {
            // Keep npm ci away from a running Vite server and Tailwind's source scan outside the ignored bin tree.
            var root = Directory.CreateTempSubdirectory("orisumi-viz-");
            try
            {
                var snapshot = Path.Combine(root.FullName, "source.zip");
                await Git("archive", "--format=zip", "-o", snapshot, source.Commit, "--", "Directory.Build.props", "Host/Viz", "Viz");
                ZipFile.ExtractToDirectory(snapshot, root.FullName);
                if (await Development.Run("npm", Path.Combine(root.FullName, DevCommand.VizDirectory), token, "ci") != 0)
                    throw new IOException("Viz: npm ci 失败。");
                output.Write(await Repository.Query(dotnet, root.FullName, token,
                    ReleaseBuild.VizArguments(site, $"{version}+{source.Commit}")));
            }
            finally { root.Delete(recursive: true); }
        }

        async Task<Dictionary<string, string?>> EnsureRelease()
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

        async Task Upload(Dictionary<string, string?> assets)
        {
            var packages = new List<ReleasePackage> { release.Package! };
            if (release.Viz is { } viz) packages.Add(viz);
            var pending = packages.Where(item => !string.Equals(assets.GetValueOrDefault(item.Name),
                "sha256:" + item.Sha256, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (assets.TryGetValue(manifestName, out var digest))
            {
                if (pending.Length != 0 || !string.Equals(digest, "sha256:" + ReleaseManifest.HashFile(manifest), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"发布 {tag} 已有 {rid} 的清单，远端清单或发布包与本地不一致。");
                output.WriteLine($"Already published: {tag} {rid}");
                return;
            }
            output.WriteLine(FormatUpdateCommand(version, local, rid));
            output.Flush();
            foreach (var item in pending)
            {
                var path = Path.Combine(local, item.Name);
                string[] uploadArgs = assets.ContainsKey(item.Name)
                    ? ["release", "upload", tag, path, "--clobber"]
                    : ["release", "upload", tag, path];
                output.Write(await Gh(uploadArgs));
            }
            output.Write(await Gh("release", "upload", tag, manifest));
        }

        async Task<Dictionary<string, string?>?> ViewAssets()
        {
            string response;
            try { response = await Gh("release", "view", tag, "--json", "assets"); }
            catch (IOException) { return null; }
            using var json = JsonDocument.Parse(response);
            return json.RootElement.GetProperty("assets").EnumerateArray().ToDictionary(
                asset => asset.GetProperty("name").GetString()!,
                asset => asset.TryGetProperty("digest", out var digest) ? digest.GetString() : null, StringComparer.Ordinal);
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
            ? "'" + directory.Replace("'", "''", StringComparison.Ordinal) + "'"
            : "'" + directory.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        return $"orisumi update {version} --from {quoted}";
    }

    private static Version? TryParseReleaseAssetVersion(string filename)
    {
        const string prefix = "orisumi-";
        if (!filename.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string rest;
        if (filename.EndsWith(".tar.gz", StringComparison.Ordinal)) rest = filename[prefix.Length..^".tar.gz".Length];
        else if (filename.EndsWith(".json", StringComparison.Ordinal)) rest = filename[prefix.Length..^".json".Length];
        else return null;
        var dash = rest.IndexOf('-');
        if (dash <= 0) return null;
        var version = ReleaseVersion.Parse(rest[..dash]);
        var platform = rest[(dash + 1)..];
        return version is not null && (platform is "osx-arm64" or "win-x64" || filename == ReleaseVersion.VizAsset(version)) ? version : null;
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

        if (release.Version != version.ToString() || !release.Components.ContainsKey("host") ||
            release.Source is not { Clean: true } || release.Source.Commit != source.Commit ||
            !installed.HasSameComponents(release) ||
            release.Package?.Name != Path.GetFileName(package)) return null;
        if (rid == "osx-arm64")
        {
            if (release.Viz is not { } viz) return null;
            var path = Path.Combine(Path.GetDirectoryName(package)!, viz.Name);
            if (!File.Exists(path) || !ReleaseManifest.HashFile(path).Equals(viz.Sha256, StringComparison.OrdinalIgnoreCase)) return null;
        }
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
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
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
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException)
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
