using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orisumi.Dev;

internal static class ExtensionBuild
{
    internal static async Task<int> Build(string checkout, string target, string version, string rid, CancellationToken token)
    {
        var source = Path.Combine(checkout, DevCommand.ExtensionDirectory);
        var code = await Development.Run("npm", source, token, "run", "build", "--", "--outDir", target);
        if (code == 0)
        {
            // Each platform's extension carries that platform's app icon.
            var platform = rid.StartsWith("win", StringComparison.Ordinal) ? "windows" : "macos";
            var icons = Directory.CreateDirectory(Path.Combine(target, "icons")).FullName;
            foreach (var size in new[] { 16, 32, 48, 128 })
                File.Copy(Path.Combine(source, "icons", $"{platform}-{size}.png"), Path.Combine(icons, $"{size}.png"), true);
            foreach (var file in Directory.EnumerateFiles(source)
                .Where(path => Path.GetExtension(path) is ".html" or ".css").Order(StringComparer.Ordinal))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(source, "manifest.json"), token))!.AsObject();
            // A numeric version change alone can still start the cached script at the old URL.
            var worker = $"worker-{version}.js";
            File.Move(Path.Combine(target, "worker.js"), Path.Combine(target, worker));
            manifest["background"]!["service_worker"] = worker;
            manifest["version"] = ChromeVersion(version);
            manifest["version_name"] = version;
            await File.WriteAllTextAsync(Path.Combine(target, "manifest.json"),
                manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", token);
        }
        return code;
    }

    // Chrome reuses a registered service worker when the numeric version is unchanged.
    // Unpacked dev builds have no release number, so use 48 bits of the component identity.
    private static string ChromeVersion(string version)
    {
        var parts = version.Split('+');
        if (parts[0] != "dev") return parts[0];
        var id = parts[1];
        return new Version(1, Convert.ToUInt16(id[..4], 16), Convert.ToUInt16(id[4..8], 16),
            Convert.ToUInt16(id[8..12], 16)).ToString();
    }
}
