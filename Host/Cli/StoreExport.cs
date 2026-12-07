using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Cli;

internal static partial class StoreExport
{
    internal static int Write(string store, string destination, TextWriter output)
    {
        var source = new Store(store);
        var target = new Store(destination);
        EnsureMigrated(source);
        if (DirectoryPaths.Contains(DirectoryPaths.Resolve(source.Root), DirectoryPaths.Resolve(target.Root)))
            throw new ArgumentException("导出目标必须位于存储目录之外。");
        var results = new List<SegmentResult>();
        foreach (var item in Segments(source, target))
        {
            try { results.Add(item.Result("exported", Copy(item), null)); }
            catch (Exception e) when (e is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException)
            {
                results.Add(item.Result("failed", null, e.Message));
            }
        }
        output.WriteLine(JsonSerializer.Serialize(new ExportResult(source.Root, target.Root, results), ExportJson.Default.ExportResult));
        return results.Any(s => s.Status == "failed") ? 1 : 0;
    }

    internal static void Backup(Store source, Store destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EnsureMigrated(source);
        foreach (var item in Segments(source, destination))
        {
            token.ThrowIfCancellationRequested();
            Copy(item);
        }
    }

    private static void EnsureMigrated(Store source)
    {
        var legacy = Path.Combine(source.Root, "observations");
        if (Directory.Exists(legacy) && Directory.EnumerateFiles(legacy, "*.sqlite", SearchOption.AllDirectories).Any())
            throw new InvalidDataException("存储目录仍包含未迁移的 v5 observations/ 数据库，请先迁移到 v6。");
    }

    private sealed record Segment(string Category, string Source, string StreamId, SegmentFileName File,
        string Path, string Final, string SourceRoot, string Destination)
    {
        internal SegmentResult Result(string status, long? bytes, string? detail) =>
            new(Category, Source, StreamId, File.ToString(), status, bytes, detail);
    }

    private static IEnumerable<Segment> Segments(Store source, Store target)
    {
        var sourceRoot = DirectoryPaths.Resolve(source.Root);
        var destination = DirectoryPaths.Resolve(target.Root);
        Directory.CreateDirectory(target.FactsRoot);
        foreach (var (category, name, stream) in source.AllSegmentStreams())
            foreach (var (path, file) in source.LatestSegments(category, name, stream))
                yield return new(category, name, stream, file, path, target.SegmentFile(category, name, stream, file), sourceRoot, destination);
    }

    private static long Copy(Segment segment)
    {
        var final = segment.Final;
        var directory = Path.GetDirectoryName(final)!;
        var resolvedDir = DirectoryPaths.Resolve(directory);
        if (!DirectoryPaths.Contains(segment.Destination, resolvedDir))
            throw new IOException($"目标分段目录指向导出目录之外：{directory}");
        // Protect live source segments from symlinked target directories pointing back into the source store.
        if (DirectoryPaths.Contains(segment.SourceRoot, resolvedDir) && !DirectoryPaths.Contains(segment.SourceRoot, segment.Destination))
            throw new IOException($"目标分段目录指向源存储目录之内：{directory}");
        Directory.CreateDirectory(directory);
        DatabaseSnapshot.CheckDestination(final);
        if (File.Exists(final))
        {
            using var previous = SegmentDb.Open(final, immutable: true);
            Identity(previous, segment);
        }

        var partial = final + ".partial";
        try
        {
            DatabaseSnapshot.DeletePartial(partial);
            using var source = SegmentDb.Open(segment.Path);
            var sealedSegment = Identity(source, segment);
            var directCopy = sealedSegment && File.GetAttributes(segment.Path).HasFlag(FileAttributes.ReadOnly);
            using var command = source.CreateCommand();
            if (!directCopy)
            {
                if (command.Scalar("PRAGMA integrity_check") is not "ok") throw new InvalidDataException("源分段未通过 SQLite 完整性检查。");
                command.Execute("VACUUM INTO $p0", partial);
                using var copy = SegmentDb.Open(partial, writable: true);
                using var check = copy.CreateCommand();
                if (check.Scalar("PRAGMA journal_mode=DELETE") is not "delete")
                    throw new InvalidDataException("快照无法切换到 DELETE 日志模式。");
                // Rollover can seal the source between the initial identity read and VACUUM's snapshot.
                sealedSegment = Identity(copy, segment);
                directCopy = sealedSegment && File.GetAttributes(segment.Path).HasFlag(FileAttributes.ReadOnly);
            }
            if (directCopy)
            {
                if (command.Scalar("PRAGMA journal_mode") is not "delete") throw new InvalidDataException("已封存分段仍有活动日志。");
                DatabaseSnapshot.DeletePartial(partial);
                File.Copy(segment.Path, partial);
            }
            var verified = SegmentChecker.Check(partial);
            if (!verified.Valid || verified.Segment is not { } info ||
                info.Category != segment.Category || info.Source != segment.Source || info.StreamId != segment.StreamId ||
                info.SegmentNo != segment.File.SegmentNo || info.Revision != segment.File.Revision ||
                (info.SealedAt != null) != sealedSegment)
                throw new InvalidDataException("分段未通过 v6 契约校验：" + string.Join("; ", verified.Errors));
            using (var copy = SegmentDb.Open(partial))
            using (var check = copy.CreateCommand())
            {
                if (check.Scalar("PRAGMA journal_mode") is not "delete")
                    throw new InvalidDataException("导出副本不是 DELETE 日志模式。");
            }
            var bytes = new FileInfo(partial).Length;
            Store.SetReadOnly(partial, sealedSegment && !OperatingSystem.IsWindows());
            var restoreReadOnly = OperatingSystem.IsWindows() && File.Exists(final) && new FileInfo(final).IsReadOnly;
            if (restoreReadOnly) Store.SetReadOnly(final, false);
            try { AtomicFile.Replace(partial, final); }
            catch
            {
                if (restoreReadOnly) Store.SetReadOnly(final, true);
                throw;
            }
            if (sealedSegment && OperatingSystem.IsWindows()) Store.SetReadOnly(final, true);
            return bytes;
        }
        finally
        {
            if (File.Exists(partial)) Store.SetReadOnly(partial, false);
            DatabaseSnapshot.DeletePartial(partial);
        }
    }

    private static bool Identity(SqliteConnection db, Segment segment)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT sealed_at FROM _segment WHERE category=$category AND source=$source AND stream_id=$id
            AND segment_no=$number AND revision=$revision AND (SELECT count(*) FROM _segment)=1
            """;
        cmd.Parameters.AddWithValue("$category", segment.Category);
        cmd.Parameters.AddWithValue("$source", segment.Source);
        cmd.Parameters.AddWithValue("$id", segment.StreamId);
        cmd.Parameters.AddWithValue("$number", segment.File.SegmentNo);
        cmd.Parameters.AddWithValue("$revision", segment.File.Revision);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw new InvalidDataException($"_segment 与分段路径不符：{db.DataSource}");
        return !row.IsDBNull(0);
    }

    private sealed record ExportResult(string Store, string Destination, List<SegmentResult> Segments);
    private sealed record SegmentResult(string Category, string Source, string StreamId, string Segment, string Status, long? Bytes, string? Detail);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
    [JsonSerializable(typeof(ExportResult))]
    private sealed partial class ExportJson : JsonSerializerContext;
}
