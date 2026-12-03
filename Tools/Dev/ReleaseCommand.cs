using System.CommandLine;
using System.ComponentModel;
using System.Globalization;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class ReleaseCommand
{
    internal static Command Create(string rid, IHostBuilder host)
    {
        var version = new Argument<string?>("version") { Arity = ArgumentArity.ZeroOrOne };
        var store = new Option<string>("--dev-store")
        {
            Description = "开发实例的存储目录。",
            DefaultValueFactory = _ => Instance.DevelopmentRoot(),
        };
        var command = new Command("release", "构建并发布已在开发实例验证的版本。") { version, store };
        command.SetAction((result, token) => Run(Repository.Require(), result.GetValue(version), result.GetRequiredValue(store),
            rid, RunProcess.Dotnet, Console.Out, token, host));
        return command;
    }

    internal static async Task Run(string checkout, string? requested, string devRoot, string rid, string dotnet, TextWriter output,
        CancellationToken token, IHostBuilder host)
    {
        var source = await ReleaseBuild.Source(checkout, token);
        if (source.Branch != "main") throw new InvalidDataException("只能在 main 分支发布。");
        if (!source.Clean) throw new InvalidDataException("工作树有未提交的改动。");
        await Git("fetch", "origin", "--tags", "--prune");
        const string main = "refs/remotes/origin/main";
        if ((await Git("for-each-ref", "--format=%(refname) %(objectname)", main)).Trim() != $"{main} {source.Commit}")
            throw new InvalidDataException("HEAD 必须等于 origin/main。请先推送提交，再发布。");

        var entry = ReleaseChangelog.Resolve(ReleaseChangelog.Read(checkout), requested);
        var version = entry.Version;
        var tag = $"v{version}";
        var tags = (await Git("tag", "--list")).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var versions = tags.Where(t => t.StartsWith("v5.", StringComparison.Ordinal))
            .Select(ReleaseVersion.Parse).OfType<Version>().OrderDescending().ToArray();
        var append = tags.Contains(tag, StringComparer.Ordinal);
        if (append && (await Git("rev-parse", $"refs/tags/{tag}^{{commit}}")).Trim() != source.Commit)
            throw new InvalidDataException(requested is null
                ? $"{ReleaseChangelog.FileName} 顶部版本 {tag} 已指向更早的提交。请先在 {ReleaseChangelog.FileName} 中添加新版本节。"
                : $"标签 {tag} 指向的提交与 HEAD 不同。");
        if (append && await HasManifest(version))
            throw new InvalidDataException($"发布 {tag} 已有 {rid} 的发布包。");

        var temporary = Directory.CreateTempSubdirectory("orisumi-release-");
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(temporary.FullName, "release")).FullName;
            var release = await ReleaseBuild.Build(checkout, directory, "prod", version.ToString(), [], rid, dotnet, token, host,
                verifyInputs: identities => VerifyDev(identities));
            if (release.Source != source || await ReleaseBuild.Source(checkout, token) != source)
                throw new InvalidDataException("构建期间工作树或 HEAD 发生变化，请重新运行 release。");

            var (dev, installed) = VerifyDev(release.Components.ToDictionary(pair => pair.Key, pair => pair.Value.Identity));
            await WriteDevStatus(dev.Store, installed, output, token, host);

            ReleaseManifest? previous = null;
            foreach (var previousVersion in versions.Where(candidate => candidate < version))
            {
                if (!await HasManifest(previousVersion)) continue;
                var name = ReleaseVersion.AssetPrefix(previousVersion, rid) + ".json";
                var download = Directory.CreateDirectory(Path.Combine(temporary.FullName, "previous")).FullName;
                await Gh("release", "download", $"v{previousVersion}", "--pattern", name, "--dir", download);
                previous = ReleaseManifest.Read(Path.Combine(download, name));
                var violations = await SchemaCompatibility.Violations(checkout, previous, release, token);
                if (violations.Count > 0)
                    throw new InvalidDataException("数据库结构有不兼容的改动：\n" + string.Join('\n', violations));
                break;
            }

            var prefix = ReleaseVersion.AssetPrefix(version, rid);
            var package = Path.Combine(temporary.FullName, prefix + ".tar.gz");
            var manifest = Path.Combine(temporary.FullName, prefix + ".json");
            await Repository.Query("tar", checkout, token, ["-czf", package, "-C", directory, "."]);
            (release with { Package = new(Path.GetFileName(package), ReleaseManifest.HashFile(package)) }).Write(manifest);

            var platformNotes = $"## {rid}\n\n" + string.Join('\n', release.Components.OrderBy(item => item.Key, StringComparer.Ordinal)
                .Select(item => $"- {item.Key}: {(previous?.Components.GetValueOrDefault(item.Key)?.Identity == item.Value.Identity
                    ? "unchanged" : "changed")} ({item.Value.Version})"));
            if (append)
            {
                var body = (await Gh("release", "view", tag, "--json", "body", "--jq", ".body")).TrimEnd('\r', '\n');
                var notes = body.Length > 0 ? body + "\n\n" + platformNotes : entry.Notes + "\n\n" + platformNotes;
                output.Write(await Gh("release", "upload", tag, package, manifest));
                output.Write(await Gh("release", "edit", tag, "--notes", notes));
            }
            else
            {
                var notes = entry.Notes + "\n\n" + platformNotes;
                output.Write(await Gh("release", "create", tag, "--target", source.Commit, "--title", tag, "--notes", notes, package, manifest));
            }
        }
        finally { temporary.Delete(recursive: true); }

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
        async Task<bool> HasManifest(Version candidate) =>
            (await Gh("release", "view", $"v{candidate}", "--json", "assets", "--jq", ".assets[].name"))
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Contains(ReleaseVersion.AssetPrefix(candidate, rid) + ".json", StringComparer.Ordinal);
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
