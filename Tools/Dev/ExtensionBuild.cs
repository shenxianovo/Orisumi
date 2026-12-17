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
            manifest["version_name"] = version;
            await File.WriteAllTextAsync(Path.Combine(target, "manifest.json"),
                manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", token);
        }
        return code;
    }
}
