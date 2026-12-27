using System.Security.Cryptography;
using System.Text;
using Orisumi.Core;

namespace Orisumi.Dev;

// Only native publish outputs go in the cache. Always sign and package a private copy.
internal sealed class BuildCache(string bucket, string key)
{
    private const string Schema = "2";
    private const string Files = "files";
    private const string Index = "index.txt";
    private static readonly Lazy<string> ToolDigest = new(() =>
    {
        var location = typeof(BuildCache).Assembly.Location;
        return location.Length > 0 && File.Exists(location) ? ReleaseManifest.HashFile(location) : "";
    });
    private readonly string guard = Path.Combine(bucket, ".lock");
    private readonly string entry = Path.Combine(bucket, key);

    internal static string? Root()
    {
        var custom = Environment.GetEnvironmentVariable("ORISUMI_BUILD_CACHE");
        if (custom is not null)
            return custom.Length == 0 || custom.Equals("off", StringComparison.OrdinalIgnoreCase) ? null : Path.GetFullPath(custom);

        var parent = OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches")
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(parent, "Orisumi", "build-cache");
    }

    internal static BuildCache Create(string root, string rid, string component, string identity, string version, string toolchain)
    {
        var inputs = string.Join('\0', Schema, ToolDigest.Value, rid, component, identity, version, toolchain);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(inputs)));
        return new(Path.Combine(root, rid, component), hash);
    }

    internal bool Restore(string directory)
    {
        if (!Directory.Exists(entry)) return false;
        using var held = Store.WaitLock(guard);
        var source = Path.Combine(entry, Files);
        List<(string Path, bool Executable)> records;
        try
        {
            var lines = File.ReadAllLines(Path.Combine(entry, Index));
            if (lines.Length < 2 || lines[0] != key) return false;
            records = new(lines.Length - 1);
            var expected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in lines[1..])
            {
                var parts = line.Split('\t', 3);
                if (parts.Length != 3 || parts[1] is not ("0" or "1")) return false;
                var rel = parts[2];
                var full = Path.Combine(source, rel);
                if (!File.Exists(full) || !ReleaseManifest.HashFile(full).Equals(parts[0], StringComparison.OrdinalIgnoreCase))
                    return false;
                var exec = parts[1] == "1";
                if (!OperatingSystem.IsWindows() && IsExecutable(full) != exec) return false;
                if (!expected.Add(rel)) return false;
                records.Add((rel, exec));
            }
            var actualCount = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Count();
            if (actualCount != expected.Count) return false;
            Directory.SetLastWriteTimeUtc(entry, DateTime.UtcNow);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
        Copy(source, directory, records);
        return true;
    }

    internal void Save(string directory)
    {
        var staging = Directory.CreateDirectory(Path.Combine(bucket, Path.GetRandomFileName()));
        try
        {
            var files = ReleaseManifest.HashFiles(directory);
            var lines = new List<string>(files.Count + 1) { key };
            var records = new List<(string Path, bool Executable)>(files.Count);
            foreach (var (rel, digest) in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var exec = !OperatingSystem.IsWindows() && IsExecutable(Path.Combine(directory, rel));
                lines.Add($"{digest}\t{(exec ? "1" : "0")}\t{rel}");
                records.Add((rel, exec));
            }
            Copy(directory, Path.Combine(staging.FullName, Files), records);
            File.WriteAllLines(Path.Combine(staging.FullName, Index), lines);
            // A second checkout can read this bucket while its entries are being replaced or evicted.
            using var held = Store.WaitLock(guard);
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            Directory.Move(staging.FullName, entry);
            foreach (var old in new DirectoryInfo(bucket).EnumerateDirectories()
                .Where(item => item.Name.Length == 64 && item.Name.All(char.IsAsciiHexDigit))
                .OrderByDescending(item => item.LastWriteTimeUtc).Skip(3))
                old.Delete(recursive: true);
        }
        finally
        {
            if (Directory.Exists(staging.FullName)) staging.Delete(recursive: true);
        }
    }

    private static bool IsExecutable(string path) =>
        !OperatingSystem.IsWindows() && File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute);

    private static void Copy(string source, string destination, IEnumerable<(string Path, bool Executable)> files)
    {
        foreach (var (file, exec) in files)
        {
            var target = Path.Combine(destination, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var origin = Path.Combine(source, file);
            File.Copy(origin, target);
            if (!OperatingSystem.IsWindows() && exec)
                File.SetUnixFileMode(target, File.GetUnixFileMode(origin));
        }
    }
}
