using Orisumi.Core;

namespace Orisumi.Dev;

internal static class ReleaseBuild
{
    internal static string[] VizArguments(string destination, string version) =>
        ["publish", "Host/Viz/Orisumi.Viz.csproj", "-c", "Release", "-r", "osx-arm64", "--self-contained",
            "-p:RuntimeFrameworkVersion=11.0.1", $"-p:InformationalVersion={version}",
            "-p:IncludeSourceRevisionInInformationalVersion=false", "-warnaserror", "-o", destination];

    internal static async Task CheckAot(string checkout, string devRoot, string[] components, string rid, string dotnet,
        TextWriter output, CancellationToken token)
    {
        var selected = Select(checkout, components, rid);
        ReleaseManifest? installed;
        try { installed = ReleaseManifest.ReadInstalled(DevInstance.Open(devRoot).Store); }
        catch (FileNotFoundException) { installed = null; }

        var projectReferences = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var temporary = Directory.CreateTempSubdirectory("orisumi-aot-");
        try
        {
            foreach (var component in selected)
            {
                var identity = await component.Identity(checkout, rid, dotnet, token, projectReferences);
                if (component.Matches(installed, rid, identity))
                {
                    output.WriteLine($"SKIP {component.Name} (与开发实例一致)");
                    continue;
                }
                foreach (var project in component.Projects(rid))
                {
                    var directory = Path.Combine(temporary.FullName, Path.GetFileNameWithoutExtension(project));
                    await PublishAot(checkout, directory, component.Name, project, $"dev+{identity}", rid, dotnet, token);
                }
            }
        }
        finally { temporary.Delete(recursive: true); }
    }

    internal sealed record Inputs(Component[] Selected, Dictionary<string, string> Identities,
        Dictionary<string, string[]> ProjectReferences);

    internal static async Task<Inputs> ReadInputs(string checkout, string[] components, string rid, string dotnet, CancellationToken token)
    {
        var selected = Select(checkout, components.Length == 0 ? [] : ["host", .. components], rid);
        var identities = new Dictionary<string, string>(StringComparer.Ordinal);
        var projectReferences = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var item in selected)
            identities.Add(item.Name, await item.Identity(checkout, rid, dotnet, token, projectReferences));
        return new(selected, identities, projectReferences);
    }

    // Skips components with an installed identity match and writes a release directory only when there is work.
    internal static async Task<ReleaseManifest> Build(string checkout, string destination, string instance, string? version,
        string[] components, string rid, string dotnet, CancellationToken token, IHostBuilder host, ReleaseManifest? installed = null,
        Inputs? inputs = null)
    {
        var source = await Source(checkout, token);
        var manifest = new ReleaseManifest(version, instance, rid, source,
            new Dictionary<string, ReleaseComponent>(StringComparer.Ordinal));
        var (selected, identities, projectReferences) = inputs ?? await ReadInputs(checkout, components, rid, dotnet, token);
        foreach (var item in selected)
        {
            var (component, project) = item;
            var directory = ReleaseManifest.ComponentDirectory(destination, component);
            var identity = identities[component];
            if (item.Matches(installed, rid, identity)) continue;
            var informationalVersion = $"{version ?? "dev"}+{identity}";
            await Publish(checkout, directory, component, project, instance, informationalVersion,
                rid, dotnet, host, token);
            manifest.Components.Add(component, new(identity, informationalVersion, ReleaseManifest.HashFiles(directory)));
        }
        // A file saved during the build would put the earlier identity on what was built from the newer content.
        foreach (var item in selected)
            if (await item.Identity(checkout, rid, dotnet, token, projectReferences) != identities[item.Name])
                throw new InvalidDataException($"{item.Name}: 构建期间源码有改动，请重新运行。");
        if (manifest.Components.Count > 0) manifest.Write(Path.Combine(destination, ReleaseManifest.FileName));
        return manifest;
    }

    internal sealed record Component(string Name, string Project)
    {
        internal string[] Projects(string rid) => Name == "host" ? Repository.HostProjects(rid) : [Project];

        internal Task<string> Identity(string checkout, string rid, string dotnet, CancellationToken token,
            Dictionary<string, string[]> projectReferences) =>
            ComponentIdentity.Read(checkout, Name == "host" ? "Host" : Path.GetDirectoryName(Project)!,
                Projects(rid), rid, dotnet, token, projectReferences);

        internal bool Matches(ReleaseManifest? installed, string rid, string identity) =>
            installed?.Platform == rid && installed.Components.GetValueOrDefault(Name)?.Identity == identity;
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

    private static async Task Publish(string checkout, string directory, string component, string project, string instance,
        string version, string rid, string dotnet, IHostBuilder host, CancellationToken token)
    {
        var publish = component == "host" ? Path.GetDirectoryName(Store.HostExecutableIn(directory))! : directory;

        await PublishAot(checkout, publish, component, project, version, rid, dotnet, token);
        if (component == "host")
        {
            var projectVersion = (await Repository.Query(dotnet, checkout, token,
                ["msbuild", project, "-nologo", $"-p:RuntimeIdentifier={rid}", "-getProperty:Version"])).Trim();
            await host.Complete(checkout, directory, instance, projectVersion, version, token);
        }
        if (component == "browser")
        {
            var extension = Path.Combine(checkout, DevCommand.ExtensionDirectory);
            if (await Development.Run("npm", extension, token, "ci") != 0 ||
                await ExtensionBuild.Build(checkout, Path.Combine(directory, "extension"), version, rid, token) != 0)
                throw new IOException("browser: Chrome extension build failed");
        }
        await Verify(directory, component, rid, version, host, token);
    }

    internal static async Task PublishAot(string checkout, string publish, string component, string project,
        string version, string rid, string dotnet, CancellationToken token)
    {
        using var build = new StringWriter();
        using var errors = new StringWriter();
        var code = await RunProcess.Run(dotnet,
            ["publish", project, "-c", "Release", "-r", rid, "-p:PublishAot=true",
                $"-p:InformationalVersion={version}", "-p:IncludeSourceRevisionInInformationalVersion=false", "-p:TreatWarningsAsErrors=true", "-warnaserror", "-tl:off", "-o", publish],
            build, token, directory: checkout, errors: errors);
        var log = build.ToString() + errors;
        await Console.Out.WriteAsync(log);
        token.ThrowIfCancellationRequested();
        if (code != 0) throw new IOException($"{component}: AOT publish exited with code {code}");
    }

    private static async Task Verify(string directory, string component, string rid, string version, IHostBuilder host, CancellationToken token)
    {
        var executable = component == "host" ? Store.HostExecutableIn(directory) :
            Path.Combine(directory, ProgramDescription.ExecutableName(component, rid));
        if (!File.Exists(executable)) throw new FileNotFoundException($"找不到发布程序：{executable}");
        var description = await ProgramDescription.Read(executable, [], token, component == "host" ? host.Run : RunProcess.RunCommand);
        if (description.Name != component || description.Version != version)
            throw new InvalidDataException($"{directory}: expected {component} {version}, found {description.Name} {description.Version}");
    }

    internal static async Task<ReleaseSource> Source(string checkout, CancellationToken token)
    {
        var commit = (await Git("rev-parse", "HEAD")).Trim();
        var branch = (await Git("branch", "--show-current")).Trim();
        var clean = (await Git("--no-optional-locks", "status", "--porcelain=v1", "--untracked-files=all")).Length == 0;
        return new(commit, Path.GetFullPath(checkout), branch.Length == 0 ? null : branch, clean);

        Task<string> Git(params string[] arguments) => Repository.Query("git", checkout, token, arguments);
    }
}
