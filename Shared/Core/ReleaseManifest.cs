using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orisumi.Core;

internal sealed record ReleaseManifest(
    [property: JsonRequired] string? Version,
    [property: JsonRequired] string Instance,
    [property: JsonRequired] string Platform,
    [property: JsonRequired] ReleaseSource Source,
    [property: JsonRequired] string Identity,
    [property: JsonRequired] Dictionary<string, string> Files)
{
    internal const string FileName = "manifest.json";

    public required string Channel { get; init; }

    internal string DisplayVersion()
    {
        var revision = Source.Commit[..Math.Min(8, Source.Commit.Length)] + (Source.Clean ? "" : "*");
        if (Version is null) return $"dev · {revision}";
        return Channel == "release" ? Version : $"{Version} ({Channel} · {revision})";
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? InstalledAtUtcMs { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReleasePackage? Package { get; init; }

    private const string ExtensionPath = "collectors/browser/extension";
    internal static string ExtensionDirectory(string root) => Path.Combine(root, ExtensionPath.Replace('/', Path.DirectorySeparatorChar));

    internal static ReleaseManifest Read(string path)
    {
        using var reader = AtomicFile.OpenText(path);
        return JsonSerializer.Deserialize(reader.ReadToEnd(), ReleaseJson.Default.ReleaseManifest) ??
            throw new InvalidDataException($"无效的发布清单：{path}");
    }

    internal static ReleaseManifest? ReadInstalled(Store store)
    {
        try { return Read(store.Manifest); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal void Write(string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(this, ReleaseJson.Default.ReleaseManifest) + "\n");

    internal bool HasSameBuild(ReleaseManifest? other) =>
        other is not null && Platform == other.Platform && Identity == other.Identity;

    internal void VerifyFor(Instance instance, string rid) => VerifyFor(instance.Name, rid);

    internal void VerifyFor(string instanceName, string rid)
    {
        if (Platform != rid) throw new InvalidDataException($"不支持的发布平台：{Platform}");
        if (Instance != instanceName) throw new InvalidDataException($"发布实例为 {Instance}，目标实例为 {instanceName}。");
        if (Version is null ? Channel != "dev" :
            Channel is not ("release" or "local") || ReleaseVersion.Parse(Version)?.ToString() != Version)
            throw new InvalidDataException("无效的构建类型或发布版本。");
        if (Source is null || !IsTreeId(Source.Commit) || Source.Branch is { Length: 0 } || !IsTreeId(Identity))
            throw new InvalidDataException("发布清单缺少有效的来源或构建标识。");
        if (Files is not { Count: > 0 }) throw new InvalidDataException("发布清单缺少文件。");
        foreach (var (path, digest) in Files)
            if (Path.IsPathRooted(path) || path.Contains('\\') || path.Split('/').Any(part => part is "" or "." or "..") ||
                digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigit))
                throw new InvalidDataException($"无效的发布文件或 SHA-256：{path}");
        if (Package is { } package && (!package.HasDigest || string.IsNullOrWhiteSpace(package.Name)))
            throw new InvalidDataException("无效的安装包名称或 SHA-256。");
    }

    // The installer and publisher know their own layout. An older updater only needs to find the host.
    internal void VerifyLayout()
    {
        if (!Files.Keys.Any(path => path.StartsWith("host/", StringComparison.Ordinal)) ||
            !Files.ContainsKey(ExtensionPath + "/manifest.json"))
            throw new InvalidDataException("发布清单缺少宿主或 Chrome 扩展。");
        foreach (var path in Files.Keys)
            if (!path.StartsWith("host/", StringComparison.Ordinal) && !path.StartsWith(ExtensionPath + "/", StringComparison.Ordinal))
                throw new InvalidDataException($"无效的发布文件路径：{path}");
    }

    private static bool IsTreeId(string? value) => value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit);

    internal void VerifyFiles(string directory)
    {
        var actual = HashFiles(directory);
        foreach (var (path, hash) in actual)
            if (!Files.TryGetValue(path, out var expected) || !hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"发布文件的 SHA-256 不匹配：{Path.Combine(directory, path)}");
        if (actual.Count != Files.Count)
            throw new InvalidDataException($"发布目录缺少清单中的文件：{directory}");
    }

    internal static Dictionary<string, string> HashFiles(string directory)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        AddFiles(new DirectoryInfo(directory));
        return new(files, StringComparer.Ordinal);

        void AddFiles(DirectoryInfo current)
        {
            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget is not null)
                    throw new InvalidDataException($"发布目录内包含符号链接：{entry.FullName}");
                if (entry is DirectoryInfo child) AddFiles(child);
                else
                {
                    var path = Path.GetRelativePath(directory, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                    if (path != FileName) files.Add(path, HashFile(entry.FullName));
                }
            }
        }
    }

    internal static string HashFile(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }
}

internal sealed record ReleasePackage(
    [property: JsonRequired] string Name,
    [property: JsonRequired] string Sha256)
{
    internal bool HasDigest => Sha256 is { Length: 64 } && Sha256.All(char.IsAsciiHexDigit);

    internal void Verify(string path)
    {
        if (!ReleaseManifest.HashFile(path).Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{Name}: 安装包 SHA-256 不匹配。");
    }
}

internal sealed record ReleaseSource(
    [property: JsonRequired] string Commit,
    [property: JsonRequired] string? Branch,
    [property: JsonRequired] bool Clean);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    RespectNullableAnnotations = true, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(ReleaseManifest))]
internal sealed partial class ReleaseJson : JsonSerializerContext;
