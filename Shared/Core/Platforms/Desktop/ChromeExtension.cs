using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orisumi.Core;

internal static partial class ChromeExtension
{
    private static partial byte[] PathBytes(string absolutePath);

    internal static string Id(string absolutePath) =>
        string.Concat(SHA256.HashData(PathBytes(absolutePath)).Take(16)
            .SelectMany(value => new[] { (char)('a' + (value >> 4)), (char)('a' + (value & 15)) }));

    internal static string DirectoryFor(Instance instance) => DirectoryFor(instance.Store);

    internal static string DirectoryFor(Store store) => DirectoryPaths.Resolve(store.BrowserExtension);

    internal static void PrintLocation(Instance instance, TextWriter output)
    {
        var directory = DirectoryFor(instance);
        output.WriteLine($"Load unpacked Chrome extension: {directory}");
        output.WriteLine($"Expected Chrome extension ID: {Id(directory)}");
    }

    internal static void Configure(string directory, Instance instance)
    {
        var manifest = Path.Combine(directory, "manifest.json");
        var content = JsonNode.Parse(File.ReadAllText(manifest)) as JsonObject ??
            throw new InvalidDataException($"无效的 Chrome 扩展清单：{manifest}");
        // Chrome truncates long names in its extension menu. Keep the instance visible.
        content["name"] = instance.Name switch { "prod" => "Orisumi", "dev" => "Orisumi Dev", var name => $"Orisumi ({name})" };
        File.WriteAllText(manifest, content.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(directory, "config.json"), FormattableString.Invariant($"{{\"instance\":\"{instance.Name}\",\"port\":{instance.BrowserPort}}}\n"));
    }

    internal static void CheckConfiguration(string directory, Instance instance)
    {
        var config = Path.Combine(directory, "config.json");
        if (!File.Exists(config)) throw new FileNotFoundException($"找不到扩展配置：{config}。请重新安装桌面包。");
        using var json = JsonDocument.Parse(File.ReadAllText(config));
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("instance", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() != instance.Name || !json.RootElement.TryGetProperty("port", out var port) ||
            port.ValueKind != JsonValueKind.Number || !port.TryGetInt32(out var number) || number != instance.BrowserPort)
            throw new InvalidDataException($"Chrome 扩展未配置给 {instance.Name}：{directory}");
    }
}
