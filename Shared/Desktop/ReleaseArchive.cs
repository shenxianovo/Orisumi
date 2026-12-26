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
