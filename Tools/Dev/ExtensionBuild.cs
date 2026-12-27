using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orisumi.Capture.Schemas;

namespace Orisumi.Dev;

internal static class ExtensionBuild
{
    internal static Command Create()
    {
        var output = new Option<string?>("--out-dir") { Description = "脚本输出目录，默认扩展项目下的 bin/extension。" };
        var command = new Command("extension", "编译 Chrome 扩展脚本并嵌入采集规则。") { output };
        command.SetAction((result, token) =>
        {
            var source = Path.Combine(Repository.Require(), DevCommand.ExtensionDirectory);
            var target = result.GetValue(output) is { } path ? Path.GetFullPath(path) : Path.Combine(source, "bin", "extension");
            return Compile(source, target, token);
        });
        return command;
    }

    private static async Task<int> Compile(string source, string output, CancellationToken token)
    {
        var code = await Development.Run("node", source, token, "node_modules/typescript/bin/tsc", "--outDir", output);
        if (code != 0) return code;

        // Content scripts are classic scripts. Keep the shared checks local to each bridge.
        var checks = Path.Combine(output, "bridge-checks.js");
        var shared = File.ReadAllText(checks);
        foreach (var site in new[] { "x", "bilibili" })
        {
            var bridge = Path.Combine(output, $"{site}-bridge.js");
            File.WriteAllText(bridge, $"(() => {{\n{shared}\n{File.ReadAllText(bridge)}\n}})();\n");
        }
        File.Delete(checks);

        var operations = new JsonArray(DriftSchemas.X.Variants.Where(v => v.Path == "operation" && !v.IsIgnored)
            .Select(v => (JsonNode)v.Value).ToArray());
        var actions = new JsonArray(DriftSchemas.XActions.Select(a => new JsonArray(a.Operation, new JsonArray(a.Action, a.Result))).ToArray());
        var page = Path.Combine(output, "x-page.js");
        File.WriteAllText(page, $"((xOperations, xActions) => {{\n{File.ReadAllText(page)}\n}})({operations.ToJsonString()}, {actions.ToJsonString()});\n");
        var endpoints = new JsonArray(DriftSchemas.Bilibili.Variants.Where(v => v.Path == "endpoint")
            .Select(v => new JsonArray(v.Value, v.IsIgnored)).ToArray());
        var bilibili = Path.Combine(output, "bilibili-page.js");
        var player = File.ReadAllText(Path.Combine(output, "bilibili-player.js"));
        var facts = File.ReadAllText(Path.Combine(output, "bilibili-facts.js"));
        File.WriteAllText(bilibili, $"((bilibiliEndpoints) => {{\n{player}\n{facts}\n{File.ReadAllText(bilibili)}\n}})({endpoints.ToJsonString()});\n");
        return 0;
    }

    internal static async Task<int> Build(string checkout, string target, string? version, string identity, string rid, CancellationToken token)
    {
        var source = Path.Combine(checkout, DevCommand.ExtensionDirectory);
        var code = await Compile(source, target, token);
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
            var worker = $"worker-{identity}.js";
            File.Move(Path.Combine(target, "worker.js"), Path.Combine(target, worker));
            manifest["background"]!["service_worker"] = worker;
            manifest["version"] = version ?? ChromeVersion(identity);
            if (version is null) manifest["version_name"] = $"dev · {identity[..8]}";
            await File.WriteAllTextAsync(Path.Combine(target, "manifest.json"),
                manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", token);
        }
        return code;
    }

    // Chrome reuses a registered service worker when the numeric version is unchanged.
    // Unpacked dev builds have no release number, so use 48 bits of the package identity.
    private static string ChromeVersion(string id)
    {
        return new Version(1, Convert.ToUInt16(id[..4], 16), Convert.ToUInt16(id[4..8], 16),
            Convert.ToUInt16(id[8..12], 16)).ToString();
    }
}
