using System.Formats.Tar;
using Orisumi.Capture.Storage;
using Orisumi.Core;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace Orisumi.Dev;

internal static class ReleaseBuild
{
    private static readonly int Parallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

    internal static async Task CheckAot(string checkout, string devRoot, string[] components, string rid, string dotnet,
        TextWriter output, CancellationToken token, IHostBuilder? host = null)
    {
        var selected = Select(checkout, components, rid);
        ReleaseManifest? installed;
        try { installed = ReleaseManifest.ReadInstalled(DevInstance.Open(devRoot).Store); }
        catch (FileNotFoundException) { installed = null; }

        var inputs = await ReadInputs(checkout, selected, rid, dotnet, token);
        var temporary = Directory.CreateTempSubdirectory("orisumi-aot-");
        try
        {
            await Prepare(checkout, temporary.FullName, null, null, inputs, installed, rid, dotnet, host ?? DevPlatform.Host, output, token);
        }
        finally { temporary.Delete(recursive: true); }
    }

    internal sealed record Inputs(Component[] Selected, Dictionary<string, string> Identities,
        Dictionary<string, Task<string[]>> ProjectReferences);

    internal static Task<Inputs> ReadInputs(string checkout, string[] components, string rid, string dotnet, CancellationToken token) =>
        ReadInputs(checkout, Select(checkout, components.Length == 0 ? [] : ["host", .. components], rid), rid, dotnet, token);

    private static async Task<Inputs> ReadInputs(string checkout, Component[] selected, string rid, string dotnet, CancellationToken token)
    {
        var identities = new Dictionary<string, string>(StringComparer.Ordinal);
        var projectReferences = new Dictionary<string, Task<string[]>>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(selected, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = token },
            async (item, cancellation) =>
            {
                var identity = await item.Identity(checkout, rid, dotnet, cancellation, projectReferences);
                lock (identities) identities.Add(item.Name, identity);
            });
        return new(selected, identities, projectReferences);
    }

    // Skips components with an installed identity match and writes a release directory only when there is work.
    internal static async Task<ReleaseManifest> Build(string checkout, string destination, string instance, string? version,
        string[] components, string rid, string dotnet, CancellationToken token, IHostBuilder host, ReleaseManifest? installed = null,
        Inputs? inputs = null, bool official = false)
    {
        var source = await Source(checkout, token);
        var manifest = new ReleaseManifest(version, instance, rid, source,
            new Dictionary<string, ReleaseComponent>(StringComparer.Ordinal))
        {
            Channel = version is null ? "dev" : official ? "release" : "local",
        };
        inputs ??= await ReadInputs(checkout, components, rid, dotnet, token);
        var built = await Prepare(checkout, destination, instance, version, inputs, installed, rid, dotnet, host, Console.Out, token);
        foreach (var component in built)
        {
            var directory = ReleaseManifest.ComponentDirectory(destination, component.Name);
            manifest.Components.Add(component.Name, new(inputs.Identities[component.Name], ReleaseManifest.HashFiles(directory)));
        }
        if (manifest.Components.Count > 0)
        {
            LinkSharedFiles(destination, manifest);
            manifest.Write(Path.Combine(destination, ReleaseManifest.FileName));
        }
        return manifest;
    }

    // Limit sharing to immutable runtime files. In particular, the extension manifest is edited on install.
    private static void LinkSharedFiles(string directory, ReleaseManifest manifest)
    {
        var shared = new Dictionary<(string Name, string Hash), string>();
        foreach (var (name, component) in manifest.Components)
        foreach (var (relative, hash) in component.Files)
        {
            var file = Path.GetFileName(relative);
            if (file is not ("e_sqlite3.dll" or "libe_sqlite3.dylib" or "AppIcon.png")) continue;
            var path = Path.Combine(ReleaseManifest.ComponentDirectory(directory, name), relative);
            if (shared.TryAdd((file, hash), path)) continue;
            File.Delete(path);
            File.CreateHardLink(path, shared[(file, hash)]);
        }
    }

    internal static void Pack(string directory, string archive, CancellationToken token)
    {
        using var file = File.Create(archive);
        using var compressed = new CompressionStream(file, level: 15);
        compressed.SetParameter(ZSTD_cParameter.ZSTD_c_nbWorkers, Math.Clamp(Environment.ProcessorCount, 1, 8));
        // Match common NativeAOT code even when other executables separate two collectors.
        compressed.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, 27);
        compressed.SetParameter(ZSTD_cParameter.ZSTD_c_enableLongDistanceMatching, 1);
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

    internal sealed record Component(string Name, string Project)
    {
        internal string[] Projects(string rid) => Name == "host" ? Repository.HostProjects(rid) : [Project];

        internal Task<string> Identity(string checkout, string rid, string dotnet, CancellationToken token,
            Dictionary<string, Task<string[]>> projectReferences) =>
            ComponentIdentity.Read(checkout, Name == "host" ? "Host" : Path.GetDirectoryName(Project)!,
                Projects(rid), rid, dotnet, token, projectReferences);

        internal bool Matches(ReleaseManifest? installed, string rid, string identity) =>
            installed is { Channel: "dev" } && installed.Platform == rid && installed.Components.GetValueOrDefault(Name)?.Identity == identity;
    }

    private static Component[] Select(string checkout, string[] components, string rid)
    {
        Component[] all =
        [
            new("host", Repository.CliProject),
            .. Repository.CollectorProjects(checkout, rid).Select(item => new Component(item.Component, item.Project)),
        ];
        if (components.Length == 0) return all;
        foreach (var component in components)
            if (!all.Any(item => item.Name == component)) throw new ArgumentException($"未知的部署组件：{component}");
        return all.Where(item => components.Contains(item.Name)).ToArray();
    }

    // AOT checks stop at verified native outputs. Instance-specific files never enter the cache.
    private static async Task<Component[]> Prepare(string checkout, string destination, string? instance, string? version,
        Inputs inputs, ReleaseManifest? installed, string rid, string dotnet, IHostBuilder host, TextWriter output, CancellationToken token)
    {
        var (selected, identities, references) = inputs;
        var pending = selected.Where(item => !item.Matches(installed, rid, identities[item.Name])).ToArray();
        if (instance is null)
            foreach (var item in selected.Except(pending)) output.WriteLine($"SKIP {item.Name} (与开发实例一致)");

        using var slots = new SemaphoreSlim(Parallelism);
        var root = BuildCache.Root();
        var toolchain = "";
        if (root is not null && pending.Length > 0)
        {
            var versions = await Task.WhenAll(Repository.Query(dotnet, checkout, token, ["--version"]),
                host.Toolchain(checkout, token));
            toolchain = versions[0].Trim() + "\0" + versions[1];
        }
        await Task.WhenAll(pending.Select(Publish));

        // Cover cached and already installed components too, including edits during signing or extension packaging.
        await Task.WhenAll(selected.Select(CheckSource));
        return pending;

        async Task CheckSource(Component item)
        {
            if (await item.Identity(checkout, rid, dotnet, token, references) != identities[item.Name])
                throw new InvalidDataException($"{item.Name}: 构建期间源码有改动，请重新运行。");
        }

        async Task Publish(Component item)
        {
            var (component, project) = item;
            var directory = ReleaseManifest.ComponentDirectory(destination, component);
            var identity = identities[component];
            var numeric = component == "host" ? version ?? "0.0.0" : "0.0.0";
            var cache = root is null ? null : BuildCache.Create(root, rid, component, identity, numeric, toolchain);
            if (cache?.Restore(directory) == true)
            {
                lock (output) output.WriteLine($"CACHED {component}");
            }
            else
            {
                var build = new NativeBuild(checkout, component, numeric, identity, rid, dotnet, slots, token);
                if (component == "host") await host.Compile(build, checkout, directory, token);
                else await build.PublishAot(project, directory);
                await Verify(directory, component, rid, identity, host, token);
                if (cache is not null)
                {
                    await CheckSource(item);
                    cache.Save(directory);
                }
            }

            if (instance is null) return;
            if (component == "host")
            {
                await host.Complete(checkout, directory, instance, version, token);
                await Verify(directory, component, rid, identity, host, token);
            }
            if (component == "browser")
            {
                var extension = Path.Combine(checkout, DevCommand.ExtensionDirectory);
                if (await Development.Run("npm", extension, token, "ci") != 0 ||
                    await ExtensionBuild.Build(checkout, Path.Combine(directory, "extension"), version, identity, rid, token) != 0)
                    throw new IOException("browser: Chrome extension build failed");
            }
        }
    }

    private static async Task Verify(string directory, string component, string rid, string identity, IHostBuilder host, CancellationToken token)
    {
        var executable = component == "host" ? Store.HostExecutableIn(directory) :
            Path.Combine(directory, ProgramDescription.ExecutableName(component, rid));
        if (!File.Exists(executable)) throw new FileNotFoundException($"找不到发布程序：{executable}");
        var description = await ProgramDescription.Read(executable, [], token, component == "host" ? host.Run : RunProcess.RunCommand);
        if (description.Name != component || description.Identity != identity)
            throw new InvalidDataException($"{directory}: expected {component} {identity}, found {description.Name} {description.Identity}");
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
