using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class SchemaCompatibility
{
    internal static async Task<List<string>> Violations(string checkout, ReleaseManifest previous, ReleaseManifest release, CancellationToken token)
    {
        const string shared = "Shared/Capture/Schema";
        var platform = Platforms.Name(release.Platform);
        var projects = Repository.CollectorProjects(checkout, release.Platform).ToDictionary(item => item.Component, item => item.Project);
        var oldShared = await Read(previous.Source.Commit, shared);
        var newShared = await Read(release.Source.Commit, shared);
        var violations = new List<string>();
        foreach (var source in previous.Components.Keys.Where(name => name != "host").Order(StringComparer.Ordinal))
        {
            if (!release.Components.ContainsKey(source))
            {
                violations.Add($"{source}: source removed");
                continue;
            }
            var directory = Path.GetDirectoryName(projects[source])!.Replace('\\', '/') + "/Schema";
            var oldSchema = await Read(previous.Source.Commit, directory);
            var newSchema = await Read(release.Source.Commit, directory);
            // A renamed directory would otherwise compare against nothing.
            if (oldSchema.Count == 0)
            {
                violations.Add($"{source}: no schema in {directory} at {previous.Source.Commit[..7]}");
                continue;
            }
            foreach (var difference in SqliteSchema.Differences(oldShared.Concat(oldSchema), newShared.Concat(newSchema)))
                violations.Add($"{source}: {difference}");
        }
        return violations;

        async Task<List<(string Name, string Sql)>> Read(string commit, string directory)
        {
            var paths = await Repository.Query("git", checkout, token,
                ["ls-tree", "-r", "-z", "--name-only", "--end-of-options", commit, "--", directory + "/"]);
            var resources = new List<(string Name, string Sql)>();
            foreach (var path in paths.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (path[(directory.Length + 1)..].Split('/') is not [var group, var file] || !file.EndsWith(".sql", StringComparison.Ordinal))
                    continue;
                var sql = await Repository.Query("git", checkout, token, ["show", "--end-of-options", $"{commit}:{path}"]);
                resources.Add(($"Schema.{group}.{file}", directory == shared ? SqliteSchema.ForPlatform(sql, platform) : sql));
            }
            return resources;
        }
    }
}
