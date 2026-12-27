using System.Formats.Tar;
using System.Text.Json;
using Orisumi.Core;
using ZstdSharp;

namespace Orisumi.Desktop;

internal static class ReleaseArchive
{
    internal const string Extension = ".tar.zst";

    internal static bool Uploaded(JsonElement asset) => asset.GetProperty("state").GetString() == "uploaded";

    internal static HashSet<string?> UploadedNames(JsonElement release) =>
        release.GetProperty("assets").EnumerateArray().Where(Uploaded).Select(asset => asset.GetProperty("name").GetString()).ToHashSet();

    internal static bool Complete(IReadOnlySet<string?> assets, string prefix) =>
        assets.Contains(prefix + ".json") && assets.Contains(prefix + Extension);

    internal static bool MatchesManifest(ReleaseManifest? packaged, ReleaseManifest release) =>
        packaged is not null && JsonElement.DeepEquals(
            JsonSerializer.SerializeToElement(packaged, ReleaseJson.Default.ReleaseManifest),
            JsonSerializer.SerializeToElement(release with { Package = null }, ReleaseJson.Default.ReleaseManifest));

    internal static ReleaseManifest? ReadPackagedManifest(string package)
    {
        try
        {
            using var file = File.OpenRead(package);
            using var input = new DecompressionStream(file);
            using var tar = new TarReader(input);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
                var name = entry.Name.Replace('\\', '/');
                if (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
                if (name != ReleaseManifest.FileName || entry.DataStream is null) continue;
                return JsonSerializer.Deserialize(entry.DataStream, ReleaseJson.Default.ReleaseManifest);
            }
            return null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or ZstdException)
        {
            return null;
        }
    }

    internal static async Task Extract(string archive, string directory, CancellationToken token)
    {
        try
        {
            using var file = File.OpenRead(archive);
            using var input = new DecompressionStream(file);
            await TarFile.ExtractToDirectoryAsync(input, DirectoryPaths.Resolve(directory), overwriteFiles: false, token);
        }
        catch (ZstdException error)
        {
            throw new InvalidDataException($"{Path.GetFileName(archive)}: {error.Message}", error);
        }
    }
}
