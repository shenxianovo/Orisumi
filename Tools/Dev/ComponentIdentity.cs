using System.Text.Json;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class ComponentIdentity
{
    internal static string[] DesktopPaths(string rid, IEnumerable<string> inputs) =>
    [
        .. inputs.Select(input => ":(top,literal)" + input),
        ":(top,exclude,glob)**/Tests/**",
        ":(top,exclude,glob)**/test/**",
        ":(top,exclude,glob)**/Platforms/Android/**",
        ":(top,exclude,glob)**/Platforms/Linux/**",
        .. Platforms.Name(rid) == "windows" ? new[] { ":(top,exclude,glob)**/Platforms/Unix/**" } : Array.Empty<string>(),
        ":(top,exclude,glob)**/Platforms/" + (Platforms.Name(rid) == "macos" ? "Windows" : "MacOS") + "/**",
    ];

    internal static async Task<string> Read(string checkout, string componentDirectory, string[] rootProjects, string rid, string dotnet,
        CancellationToken token, Dictionary<string, Task<string[]>>? projectReferences = null)
    {
        projectReferences ??= new(StringComparer.Ordinal);
        var inputs = new HashSet<string>(StringComparer.Ordinal) { Relative(componentDirectory) };
        var projects = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in rootProjects)
            await AddProject(Path.GetFullPath(project, checkout));

        return await Repository.WorkTree(checkout, token, DesktopPaths(rid, inputs.Order(StringComparer.Ordinal)));

        async Task AddProject(string path)
        {
            if (!projects.Add(path)) return;
            var directory = Path.GetDirectoryName(path)!;
            inputs.Add(Relative(directory));
            for (var parent = new DirectoryInfo(directory); parent is not null && DirectoryPaths.Contains(checkout, parent.FullName);
                parent = parent.Parent)
            {
                foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
                {
                    var file = Path.Combine(parent.FullName, name);
                    if (File.Exists(file)) inputs.Add(Relative(file));
                }
            }
            Task<string[]> references;
            lock (projectReferences)
            {
                if (!projectReferences.TryGetValue(path, out references!))
                    projectReferences.Add(path, references = QueryReferences(path));
            }
            foreach (var reference in await references) await AddProject(reference);
        }

        async Task<string[]> QueryReferences(string path)
        {
            var output = await Repository.Query(dotnet, checkout, token,
                ["msbuild", path, "-nologo", "-p:Configuration=Release", $"-p:RuntimeIdentifier={rid}",
                    "-p:PublishAot=true", "-getItem:ProjectReference"]);
            using var json = JsonDocument.Parse(output);
            return json.RootElement.GetProperty("Items").GetProperty("ProjectReference").EnumerateArray()
                .Select(reference => reference.GetProperty("FullPath").GetString()!).ToArray();
        }

        string Relative(string path)
        {
            var full = Path.GetFullPath(path, checkout);
            if (!DirectoryPaths.Contains(checkout, full))
                throw new InvalidDataException($"组件输入必须位于检出内：{full}");
            return Path.GetRelativePath(checkout, full).Replace(Path.DirectorySeparatorChar, '/');
        }
    }
}
