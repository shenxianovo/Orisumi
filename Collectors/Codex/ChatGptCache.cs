using System.IO.Compression;
using System.Text;
using ZstdSharp;

namespace Orisumi.Collectors.Codex;

// Chromium Simple Cache stores the body (stream 1), then HTTP metadata (stream 0).
// Inspect the key before loading either stream. A filename alone says nothing about the origin.
internal static class ChatGptCache
{
    private const ulong HeaderMagic = 0xfcfb6d1ba7725c30;
    private const ulong FooterMagic = 0xf4fa6f45970d41d8;
    private const int FooterSize = 24;
    private const int Limit = 32 * 1024 * 1024;

    internal static string DirectoryFor(string home)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.TrimEndingDirectorySeparator(home).Equals(Path.Combine(profile, ".codex"),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return Path.Combine(home, "Cache", "Cache_Data");
        var root = OperatingSystem.IsMacOS() ? Path.Combine(profile, "Library", "Caches")
            : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var relative = Path.Combine("Codex", "Default", "Cache", "Cache_Data");
        if (OperatingSystem.IsWindows())
        {
            var packaged = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Packages", "OpenAI.Codex_2p2nqsd0c76g0", "LocalCache", "Roaming", relative);
            if (Directory.Exists(packaged)) return packaged;
        }
        return Path.Combine(root, relative);
    }

    internal static (string? Id, byte[] Body)? Read(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new BinaryReader(file);
        if (file.Length < 24 || reader.ReadUInt64() != HeaderMagic || reader.ReadInt32() != 5) return null;
        var length = reader.ReadInt32();
        if (length is <= 0 or > 16384 || file.Length < 24 + length) return null;
        file.Position = 24;
        var key = Encoding.ASCII.GetString(reader.ReadBytes(length));
        var url = key[(key.LastIndexOf(' ') + 1)..].Split('?', 2)[0];
        const string prefix = "https://chatgpt.com/backend-api/conversation";
        string? id = null;
        if (url != prefix + "s")
        {
            if (!url.StartsWith(prefix + "/", StringComparison.Ordinal) && !url.StartsWith(prefix + "s/", StringComparison.Ordinal)) return null;
            id = url[(url.IndexOf('/', prefix.Length) + 1)..];
            if (!Guid.TryParseExact(id, "D", out _)) return null;
        }

        var start = file.Position;
        var footer = file.Length - FooterSize;
        if (footer < start + FooterSize) throw new InvalidDataException();
        file.Position = footer;
        if (reader.ReadUInt64() != FooterMagic) throw new InvalidDataException();
        var flags = reader.ReadInt32();
        reader.ReadInt32(); // stream 0 checksum
        var headersLength = reader.ReadInt32();
        var bodyEnd = footer - ((flags & 2) != 0 ? 32 : 0) - headersLength - FooterSize;
        if (headersLength is < 0 or > 1048576 || bodyEnd < start || bodyEnd - start > Limit) throw new InvalidDataException();
        file.Position = bodyEnd;
        if (reader.ReadUInt64() != FooterMagic) throw new InvalidDataException();
        file.Position = bodyEnd + FooterSize;
        var headers = Encoding.Latin1.GetString(reader.ReadBytes(headersLength));
        var status = headers.IndexOf("HTTP/", StringComparison.Ordinal);
        var fields = headers[(status < 0 ? 0 : status)..].Split('\0');
        if (status >= 0 && fields[0].Split(' ', 3).ElementAtOrDefault(1) != "200") return null;
        const string name = "content-encoding:";
        var encoding = fields.FirstOrDefault(line => line.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            ?[name.Length..].Trim().ToLowerInvariant() ?? "";
        file.Position = start;
        var body = new byte[(int)(bodyEnd - start)];
        file.ReadExactly(body);
        if (encoding is "" or "identity") return (id, body);
        using var input = new MemoryStream(body);
        using Stream decompressor = encoding switch
        {
            "br" => new BrotliStream(input, CompressionMode.Decompress),
            "gzip" => new GZipStream(input, CompressionMode.Decompress),
            "zstd" => new DecompressionStream(input, checkEndOfStream: true),
            _ => throw new InvalidDataException()
        };
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        try
        {
            while ((read = decompressor.Read(buffer)) > 0)
            {
                if (output.Length + read > Limit) throw new InvalidDataException();
                output.Write(buffer, 0, read);
            }
        }
        catch (InvalidOperationException error) when (encoding == "br")
        {
            throw new InvalidDataException("Invalid Brotli response", error);
        }
        return (id, output.ToArray());
    }
}
