using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orisumi.Core;

// A store's directories and the database each source writes; overview/storage.mdx describes the layout and rules.
// No other code composes paths inside a store.
public sealed partial class Store(string root)
{
    public string Root { get; } = Path.GetFullPath(root);
    public string State => Path.Combine(Root, "state");
    public string SyncConfig => Path.Combine(Root, "sync.json");
    public string Logs => Path.Combine(Root, "logs");

    public string App => Path.Combine(Root, "app");
    internal string AppLock => Path.Combine(App, ".lock");
    internal string Manifest => Path.Combine(App, ReleaseManifest.FileName);
    public string Host => Path.Combine(App, "host");
    internal string HostExecutable => HostExecutableIn(Host);
    internal static partial string HostExecutableIn(string release);
    public string Collectors => Path.Combine(App, "collectors");
    public string Collector(string name) => Path.Combine(Collectors, name);

    internal string ObservationsRoot => Path.Combine(Root, "observations");
    internal string Backups => Path.Combine(Root, "backups");

    public string Observations(string source) => Path.Combine(ObservationsRoot, source);

    public IEnumerable<string> Sources() => Directory.Exists(ObservationsRoot)
        ? Directory.EnumerateDirectories(ObservationsRoot).Select(Path.GetFileName).OfType<string>()
        : [];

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

    public IEnumerable<(string Category, string Source, string StreamId)> AllSegmentStreams()
    {
        foreach (var source in FactSources())
            foreach (var stream in FactStreams(source)) yield return ("facts", source, stream);
        foreach (var stream in StatementStreams()) yield return ("statements", "statements", stream);
        foreach (var pipeline in ReadingPipelines())
            foreach (var stream in ReadingStreams(pipeline)) yield return ("readings", pipeline, stream);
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

    // Every database of the source here: the one written now, earlier ones and copies from other devices.
    public IReadOnlyList<string> Databases(string source)
    {
        var directory = Observations(source);
        return Directory.Exists(directory) ? Directory.GetFiles(directory, "*.sqlite").Order(StringComparer.Ordinal).ToArray() : [];
    }

    // The database the source writes on this host, or null before its first capture. Reading never starts one.
    public string? CurrentDatabase(string source) =>
        ReadPointer(source) is { } pointer && Database(source, pointer.DatabaseId) is var path && File.Exists(path) ? path : null;

    // The database the source writes on this host, as an existing or new empty file named by its database ID.
    // A new one starts when there is none, its file is gone, or the pointer was written on other hardware,
    // such as a store copied to a new Mac. Unknown hardware cannot prove a move, so it keeps the current one.
    // Also returns the host the database is bound to, which the collector records when it creates the database.
    public (string Path, string DatabaseId, string Platform, string? HardwareUuid, string? MachineGuid) WritableDatabase(string source)
    {
        using var guard = WaitLock(LockFile(source));
        var host = HostIdentity.Read();
        if (ReadPointer(source) is { } pointer && File.Exists(Database(source, pointer.DatabaseId)) &&
            host.MatchesDatabase(pointer.Platform, pointer.HardwareUuid, pointer.MachineGuid))
            return (Database(source, pointer.DatabaseId), pointer.DatabaseId, host.Platform, pointer.HardwareUuid, pointer.MachineGuid);

        var databaseId = Guid.NewGuid().ToString("N");
        var path = Database(source, databaseId);
        Directory.CreateDirectory(Observations(source));
        // Created under the lock, so a concurrent caller sees the file and does not start another database.
        CreateDatabaseFile(path);
        var pointerPath = PointerFile(source);
        Directory.CreateDirectory(Path.GetDirectoryName(pointerPath)!);
        File.WriteAllText(pointerPath + ".tmp", JsonSerializer.Serialize(new Pointer(databaseId, host.HardwareUuid, host.Platform, host.MachineGuid), PointerJson.Default.Pointer));
        AtomicFile.Replace(pointerPath + ".tmp", pointerPath);
        return (path, databaseId, host.Platform, host.HardwareUuid, host.MachineGuid);
    }

    // An empty database file with the access every database in a store has: 0600 on macOS, the store ACL on Windows.
    public static partial void CreateDatabaseFile(string path);

    public string Database(string source, string databaseId) => Path.Combine(Observations(source), databaseId + ".sqlite");

    private string CurrentDirectory => Path.Combine(State, "current");
    private string PointerFile(string source) => Path.Combine(CurrentDirectory, source + ".json");

    public bool IsPointedTo(string databaseId) => Directory.Exists(CurrentDirectory) &&
        Directory.EnumerateFiles(CurrentDirectory, "*.json").Any(path =>
            !Path.GetFileName(path).StartsWith("v6.", StringComparison.Ordinal) &&
            string.Equals(ReadPointerFile(path)?.DatabaseId, databaseId, StringComparison.OrdinalIgnoreCase));

    // A pointer from another platform, as in a copied store, is not this host's. A damaged one is an error rather than a
    // reason to start another database.
    private Pointer? ReadPointer(string source)
    {
        var pointer = ReadPointerFile(PointerFile(source));
        return pointer?.Platform == Platforms.Current ? pointer : null;
    }

    private static Pointer? ReadPointerFile(string path)
    {
        Pointer? pointer;
        try { pointer = JsonSerializer.Deserialize(File.ReadAllText(path), PointerJson.Default.Pointer); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException error) { throw new InvalidDataException($"无效的数据库指针：{path}：{error.Message}", error); }
        if (pointer is not { DatabaseId: { Length: 32 } id } || !Guid.TryParseExact(id, "N", out _))
            throw new InvalidDataException($"无效的数据库指针：{path}");
        return pointer;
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

    private sealed record Pointer([property: JsonRequired] string DatabaseId, string? HardwareUuid, [property: JsonRequired] string Platform,
        string? MachineGuid);

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
    [JsonSerializable(typeof(Pointer))]
    private sealed partial class PointerJson : JsonSerializerContext;
}
