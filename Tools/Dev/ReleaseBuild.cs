using System.Formats.Tar;
using System.Text.Json;
using Orisumi.Capture.Storage;
using Orisumi.Core;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace Orisumi.Dev;

internal static class ReleaseBuild
{
    private static readonly int Parallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

    internal static bool Matches(ReleaseManifest? installed, string rid, string identity) =>
        installed is { Instance: "dev", Channel: "dev" } && installed.Platform == rid && installed.Identity == identity;

    internal static async Task CheckAot(string checkout, string devRoot, string rid, string dotnet,
        TextWriter output, CancellationToken token, IHostBuilder? host = null)
    {
        ReleaseManifest? installed;
        try { installed = ReleaseManifest.ReadInstalled(DevInstance.Open(devRoot).Store); }
        catch (Exception error) when (error is FileNotFoundException or JsonException) { installed = null; }

        var identity = await BuildInputs.Identity(checkout, rid, token);
        if (Matches(installed, rid, identity))
        {
            output.WriteLine("SKIP host (与开发实例一致)");
            return;
        }

        var temporary = Directory.CreateTempSubdirectory("orisumi-aot-");
        try
        {
            await Compile(checkout, temporary.FullName, null, null, identity, rid, dotnet, host ?? DevPlatform.Host, token);
            await CheckSource(checkout, rid, identity, token);
        }
        finally { temporary.Delete(recursive: true); }
    }

    internal static async Task<ReleaseManifest> Build(string checkout, string destination, string instance, string? version,
        string rid, string dotnet, CancellationToken token, IHostBuilder host, string? identity = null, bool official = false)
    {
        var source = await Source(checkout, token);
        identity ??= await BuildInputs.Identity(checkout, rid, token);
        await Compile(checkout, Path.Combine(destination, "host"), instance, version, identity, rid, dotnet, host, token);
        var extension = Path.Combine(checkout, DevCommand.ExtensionDirectory);
        if (await Development.Run("npm", extension, token, "ci") != 0 ||
            await ExtensionBuild.Build(checkout, ReleaseManifest.ExtensionDirectory(destination), version, identity, rid, token) != 0)
            throw new IOException("browser: Chrome extension build failed");
        await CheckSource(checkout, rid, identity, token);

        var manifest = new ReleaseManifest(version, instance, rid, source, identity, ReleaseManifest.HashFiles(destination))
        {
            Channel = version is null ? "dev" : official ? "release" : "local",
        };
        manifest.Write(Path.Combine(destination, ReleaseManifest.FileName));
        return manifest;
    }

    private static async Task Compile(string checkout, string directory, string? instance, string? version, string identity,
        string rid, string dotnet, IHostBuilder host, CancellationToken token)
    {
        using var slots = new SemaphoreSlim(Parallelism);
        var build = new NativeBuild(checkout, version, identity, rid, dotnet, slots, token);
        await host.Compile(build, checkout, directory, token);
        if (instance is not null) await host.Complete(checkout, directory, instance, version, token);

        var executable = Store.HostExecutableIn(directory);
        if (!File.Exists(executable)) throw new FileNotFoundException($"找不到发布程序：{executable}");
        var description = await ProgramDescription.Read(executable, [], token, host.Run);
        if (description.Name != "host" || description.Identity != identity)
            throw new InvalidDataException($"{directory}: expected host {identity}, found {description.Name} {description.Identity}");
    }

    private static async Task CheckSource(string checkout, string rid, string identity, CancellationToken token)
    {
        if (await BuildInputs.Identity(checkout, rid, token) != identity)
            throw new InvalidDataException("构建期间源码有改动，请重新运行。");
    }

    internal static void Pack(string directory, string archive, CancellationToken token)
    {
        using var file = File.Create(archive);
        using var compressed = new CompressionStream(file, level: 15);
        compressed.SetParameter(ZSTD_cParameter.ZSTD_c_nbWorkers, Math.Clamp(Environment.ProcessorCount, 1, 8));
        using var tar = new TarWriter(compressed, TarEntryFormat.Pax, leaveOpen: true);
        var manifest = Path.Combine(directory, ReleaseManifest.FileName);
        tar.WriteEntry(manifest, ReleaseManifest.FileName);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (path == manifest) continue;
            var name = Path.GetRelativePath(directory, path).Replace('\\', '/');
            using var input = File.OpenRead(path);
            var id = FileIdentity.Of(input);
            if (files.TryAdd(id, name)) tar.WriteEntry(path, name);
            else tar.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, name) { LinkName = files[id] });
        }
    }

    internal static async Task<ReleaseSource> Source(string checkout, CancellationToken token)
    {
        var commit = (await Git("rev-parse", "HEAD")).Trim();
        var branch = (await Git("branch", "--show-current")).Trim();
        var clean = (await Git("--no-optional-locks", "status", "--porcelain=v1", "--untracked-files=all")).Length == 0;
        return new(commit, branch.Length == 0 ? null : branch, clean);

        Task<string> Git(params string[] arguments) => Repository.Query("git", checkout, token, arguments);
    }
}
