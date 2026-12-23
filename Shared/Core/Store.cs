using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orisumi.Core;

// A store's directories and the database each source writes; overview/storage.mdx describes the layout and rules.
// No other code composes paths inside a store.
public sealed partial class Store(string root)
{
    public string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    public string State => Path.Combine(Root, "state");
    public string SyncConfig => Path.Combine(Root, "sync.json");
    public string XiaomiConfig => Path.Combine(Root, "xiaomi.json");
    public bool CollectorEnabled(string name) => name != "xiaomi" || File.Exists(XiaomiConfig);
    public string Logs => Path.Combine(Root, "logs");

    public string App => Path.Combine(Root, "app");
    internal string AppLock => Path.Combine(App, ".lock");
    internal string Manifest => Path.Combine(App, ReleaseManifest.FileName);
    public string Host => Path.Combine(App, "host");
    internal string HostExecutable => HostExecutableIn(Host);
    internal static partial string HostExecutableIn(string release);
    public string Collectors => Path.Combine(App, "collectors");
    public string Collector(string name) => Path.Combine(Collectors, name);

    internal string Backups => Path.Combine(Root, "backups");

    public string FactsRoot => Path.Combine(Root, "facts");
    public string StatementsRoot => Path.Combine(Root, "statements");
    public string ReadingsRoot => Path.Combine(Root, "readings");
    public string ArchiveRoot => Path.Combine(Root, "archive");
    public string DerivedRoot => Path.Combine(Root, "derived");
    public static partial void SetReadOnly(string path, bool readOnly);

    public static bool IsStreamId(string? id) => id is { Length: 32 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static void ValidateSegmentSource(string category, string source)
    {
        if (category is not ("facts" or "statements" or "readings") || !Instance.IsName(source))
            throw new ArgumentException($"Invalid segment category or source: {category}/{source}");
    }

    public string StreamDirectory(string category, string sourceOrPipeline, string streamId)
    {
        ValidateSegmentSource(category, sourceOrPipeline);
        if (!IsStreamId(streamId)) throw new ArgumentException($"Invalid stream ID: {streamId}");
        return category == "statements" ? Path.Combine(StatementsRoot, streamId) :
            Path.Combine(Root, category, sourceOrPipeline, streamId);
    }

    public string SegmentPointerFile(string category, string sourceOrPipeline)
    {
        ValidateSegmentSource(category, sourceOrPipeline);
        return PointerFile($"v6.{category}.{sourceOrPipeline}");
    }

    public string SegmentFile(string category, string sourceOrPipeline, string streamId, SegmentFileName file)
    {
        if (file.SegmentNo == 0) throw new ArgumentException("Invalid default segment file name");
        return Path.Combine(StreamDirectory(category, sourceOrPipeline, streamId), file.ToString());
    }

    public IEnumerable<string> FactSources() => Subdirectories(FactsRoot).Where(Instance.IsName);
    public IEnumerable<string> FactStreams(string source)
    {
        ValidateSegmentSource("facts", source);
        return Subdirectories(Path.Combine(FactsRoot, source)).Where(IsStreamId);
    }

    public IEnumerable<string> StatementStreams() => Subdirectories(StatementsRoot).Where(IsStreamId);
    public IEnumerable<string> ReadingPipelines() => Subdirectories(ReadingsRoot).Where(Instance.IsName);

    public IEnumerable<string> ReadingStreams(string pipeline)
    {
        ValidateSegmentSource("readings", pipeline);
        return Subdirectories(Path.Combine(ReadingsRoot, pipeline)).Where(IsStreamId);
    }

    public IEnumerable<(string Category, string Source, string StreamId)> AllSegmentStreams(Action<string>? checkDirectory = null)
    {
        foreach (var category in new[] { "facts", "statements", "readings" })
        {
            var root = Path.Combine(Root, category);
            checkDirectory?.Invoke(root);
            var sources = category == "statements" ? ["statements"] : Subdirectories(root).Where(Instance.IsName);
            foreach (var source in sources)
            {
                var directory = category == "statements" ? root : Path.Combine(root, source);
                checkDirectory?.Invoke(directory);
                foreach (var stream in Subdirectories(directory).Where(IsStreamId))
                {
                    checkDirectory?.Invoke(Path.Combine(directory, stream));
                    yield return (category, source, stream);
                }
            }
        }
    }

    public IReadOnlyList<(string Path, SegmentFileName File)> LatestSegments(string category, string sourceOrPipeline, string streamId) =>
        Segments(category, sourceOrPipeline, streamId).GroupBy(s => s.File.SegmentNo).Select(group => group.Last()).ToArray();

    private static IEnumerable<string> Subdirectories(string path) => Directory.Exists(path)
        ? Directory.EnumerateDirectories(path).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal) : [];

    public IEnumerable<(string Path, SegmentFileName File)> Segments(string category, string sourceOrPipeline, string streamId) =>
        ListSegments(StreamDirectory(category, sourceOrPipeline, streamId));

    internal static IEnumerable<(string Path, SegmentFileName File)> ListSegments(string directory) =>
        from path in Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.sqlite") : []
        let parsed = SegmentFileName.Parse(Path.GetFileName(path))
        where parsed.HasValue
        let file = parsed.GetValueOrDefault()
        orderby file.SegmentNo, file.Revision
        select (path, file);

    public string LockFile(string name) => Path.Combine(State, "locks", name + ".lock");

    // An empty database file with the access every database in a store has: 0600 on macOS, the store ACL on Windows.
    public static partial void CreateDatabaseFile(string path);

    private string CurrentDirectory => Path.Combine(State, "current");
    private string PointerFile(string source) => Path.Combine(CurrentDirectory, source + ".json");

    public string? ReadSegmentStreamId(string category, string sourceOrPipeline) =>
        ReadSegmentPointer(SegmentPointerFile(category, sourceOrPipeline))?.StreamId;

    public bool IsSegmentStreamPointedTo(string category, string sourceOrPipeline, string streamId) =>
        ReadSegmentStreamId(category, sourceOrPipeline) == streamId || Directory.Exists(CurrentDirectory) &&
        Directory.EnumerateFiles(CurrentDirectory, "v6.*.json").Any(path => ReadSegmentPointer(path)?.StreamId == streamId);

    public string SupersededSegmentFile(string category, string sourceOrPipeline, string streamId, SegmentFileName file) =>
        Path.Combine(ArchiveRoot, "superseded", Path.GetRelativePath(Root, SegmentFile(category, sourceOrPipeline, streamId, file)));

    internal static SegmentPointer? ReadSegmentPointer(string path)
    {
        try
        {
            var parent = Path.GetDirectoryName(path);
            if (parent != null && new DirectoryInfo(parent).LinkTarget != null)
                throw new InvalidDataException($"Linked pointer directory: {parent}");
            if (new FileInfo(path).LinkTarget != null)
                throw new InvalidDataException($"Linked segment pointer: {path}");
            var pointer = JsonSerializer.Deserialize(File.ReadAllText(path), StoreJson.Default.SegmentPointer);
            if (pointer == null || !IsStreamId(pointer.StreamId) || !HostIdentity.IsKnownPlatform(pointer.Platform) ||
                pointer.FileName == null || SegmentFileName.Parse(pointer.FileName) == null)
                throw new InvalidDataException($"Invalid segment pointer: {path}");
            return pointer;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException e) { throw new InvalidDataException($"Invalid segment pointer: {path}", e); }
    }

    // Concurrent writers wait for short store operations such as selecting the current database.
    internal static FileStream WaitLock(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for (var waited = Stopwatch.StartNew(); ; Thread.Sleep(20))
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (waited.Elapsed < TimeSpan.FromSeconds(10)) { }
        }
    }

}

internal sealed record SegmentPointer(string StreamId, string FileName, string Platform, string? HardwareUuid, string? MachineGuid, long BaseBytes = 0);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(SegmentPointer))]
internal sealed partial class StoreJson : JsonSerializerContext;
