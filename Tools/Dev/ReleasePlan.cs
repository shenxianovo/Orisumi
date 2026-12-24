using System.Text.Json;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class ReleasePlan
{
    internal const string Android = "android-arm64";
    internal static readonly string[] PlatformsToCheck = ["osx-arm64", "win-x64", Android];
    internal static bool Uploaded(JsonElement asset) => asset.GetProperty("state").GetString() == "uploaded";

    // A tag alone doesn't mean a platform finished uploading. The desktop manifest is uploaded last.
    internal static async Task<Dictionary<string, Version>> Latest(string checkout, CancellationToken token, Version? before = null)
    {
        var response = await Repository.Query("gh", checkout, token,
            ["api", "repos/{owner}/{repo}/releases?per_page=100", "--paginate", "--slurp"]);
        using var pages = JsonDocument.Parse(response);
        var latest = new Dictionary<string, Version>();
        foreach (var page in pages.RootElement.EnumerateArray())
        foreach (var release in page.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
            var tag = release.GetProperty("tag_name").GetString();
            if (tag?.StartsWith("v6.", StringComparison.Ordinal) != true || ReleaseVersion.Parse(tag) is not { } version ||
                before is not null && version >= before) continue;
            var files = release.GetProperty("assets").EnumerateArray().Where(Uploaded)
                .Select(asset => asset.GetProperty("name").GetString()).ToHashSet();
            foreach (var rid in PlatformsToCheck)
            {
                var prefix = ReleaseVersion.AssetPrefix(version, rid);
                if (version > latest.GetValueOrDefault(rid) && (rid == Android
                    ? files.Contains(prefix + ".apk")
                    : files.Contains(prefix + ".json") && files.Contains(prefix + ".tar.gz")))
                    latest[rid] = version;
            }
        }
        return latest;
    }

    internal static async Task<bool> Changed(string checkout, string tree, string rid, Version? previous, CancellationToken token)
    {
        if (previous is null) return true;
        var paths = rid == Android ? AndroidBuild.Inputs :
            ComponentIdentity.DesktopPaths(rid, ["Directory.Build.props", "Directory.Build.targets", "Host", "Shared", "Collectors"]);
        // A move across platforms must count as both a removal and an addition.
        var diff = await Repository.Query("git", checkout, token,
            ["diff", "--no-renames", "--name-only", "-z", $"refs/tags/v{previous}", tree, "--", .. paths]);
        return diff.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(path =>
            rid == Android || path.Split('/', 3) is not ["Collectors", var collector, _] || Platforms.Runs(collector.ToLowerInvariant(), rid));
    }

    internal static async Task<int> Preview(string checkout, string? verify, string devRoot, CancellationToken token)
    {
        await Repository.Query("git", checkout, token, ["fetch", "origin", "--tags"]);
        var latest = await Latest(checkout, token);
        var tree = await Repository.WorkTree(checkout, token);
        foreach (var rid in PlatformsToCheck)
        {
            if (verify is not null && rid != verify) continue;
            var previous = latest.GetValueOrDefault(rid);
            var changed = await Changed(checkout, tree, rid, previous, token);
            Console.WriteLine($"{(changed ? "BUILD" : "SKIP")} {rid} ({(previous is null ? "首次发布" : $"对比 v{previous}")})");
            if (changed && verify is not null)
            {
                var dev = typeof(ReleasePlan).Assembly.Location;
                Task<int> Run(params string[] args) => Development.Run(RunProcess.Dotnet, checkout, token, [dev, .. args]);
                if (rid == Android)
                {
                    if (await Run("dev", "android") != 0) return 1;
                    return await Run("check", "Android", "Schema", "Day", "Sync");
                }
                if (await Run("deploy", "--store", devRoot) != 0) return 1;
                return await Run("check");
            }
        }
        return 0;
    }
}
