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
        if (DirectoryPaths.Contains(DirectoryPaths.Resolve(source.Root), DirectoryPaths.Resolve(target.Root)))
            throw new ArgumentException("导出目标必须位于存储目录之外。");
        SegmentContract.RequireCurrent(target, recoverJournals: false);
        var results = new List<SegmentResult>();
        foreach (var item in Segments(source, target))
        {
            try { results.Add(Copy(item)); }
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
        foreach (var item in Segments(source, destination))
        {
            token.ThrowIfCancellationRequested();
            Copy(item);
        }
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

    private static SegmentResult Copy(Segment segment)
    {
        var final = segment.Final;
        var directory = Path.GetDirectoryName(final)!;
        var resolvedDir = DirectoryPaths.Resolve(directory);
        if (!DirectoryPaths.Contains(segment.Destination, resolvedDir))
            throw new IOException($"目标分段目录指向导出目录之外：{directory}");
        // Protect live source segments from symlinked target directories pointing back into the source store.
        if (DirectoryPaths.Contains(segment.SourceRoot, resolvedDir) && !DirectoryPaths.Contains(segment.SourceRoot, segment.Destination))
            throw new IOException($"目标分段目录指向源存储目录之内：{directory}");
        // A live store's current streams hold facts written after any snapshot of them.
        if (new Store(segment.Destination).IsSegmentStreamPointedTo(segment.Category, segment.Source, segment.StreamId))
            throw new IOException($"目标存储正在写入这条流，不覆盖：{directory}");
        Directory.CreateDirectory(directory);
        DatabaseSnapshot.CheckDestination(final);

        var partial = final + ".partial";
        try
        {
            DatabaseSnapshot.DeletePartial(partial);
            using var source = SegmentDb.Open(segment.Path);
            var header = Identity(source, segment, segment.File);
            using var command = source.CreateCommand();
            if (!header.Version.Sealed)
            {
                if (command.Scalar("PRAGMA integrity_check") is not "ok") throw new InvalidDataException("源分段未通过 SQLite 完整性检查。");
                command.Execute("VACUUM INTO $p0", partial);
                using var copy = SegmentDb.Open(partial, writable: true);
                using var check = copy.CreateCommand();
                if (check.Scalar("PRAGMA journal_mode=DELETE") is not "delete")
                    throw new InvalidDataException("快照无法切换到 DELETE 日志模式。");
                // Rollover can seal the source between the initial identity read and VACUUM's snapshot.
                header = Identity(copy, segment, segment.File);
            }
            if (header.Version.Sealed)
            {
                // The digest of a sealed revision identifies the original bytes, regardless of file permissions.
                if (command.Scalar("PRAGMA journal_mode") is not "delete" ||
                    new FileInfo(segment.Path + "-wal") is { Exists: true, Length: > 0 })
                    throw new InvalidDataException("已封存分段仍有活动日志。");
                DatabaseSnapshot.DeletePartial(partial);
                File.Copy(segment.Path, partial);
            }
            var sealedSegment = header.Version.Sealed;
            var verified = SegmentChecker.Check(partial);
            if (!verified.Valid || verified.Segment is not { } info ||
                info.Category != segment.Category || info.Source != segment.Source || info.StreamId != segment.StreamId ||
                info.SegmentNo != segment.File.SegmentNo || info.Revision != segment.File.Revision ||
                (info.SealedAt != null) != sealedSegment)
                throw new InvalidDataException("分段未通过契约校验：" + string.Join("; ", verified.Errors));
            using (var copy = SegmentDb.Open(partial))
            using (var check = copy.CreateCommand())
            {
                if (check.Scalar("PRAGMA journal_mode") is not "delete")
                    throw new InvalidDataException("导出副本不是 DELETE 日志模式。");
            }
            if (!NeedsInstall(segment, header, partial))
            {
                if (sealedSegment && !new FileInfo(final).IsReadOnly) Store.SetReadOnly(final, true);
                return segment.Result("skipped", new FileInfo(final).Length, null);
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
            return segment.Result("exported", bytes, null);
        }
        finally
        {
            if (File.Exists(partial)) Store.SetReadOnly(partial, false);
            DatabaseSnapshot.DeletePartial(partial);
        }
    }

    private sealed record Header(SegmentVersion Version, DatabaseHost Host);

    private static bool NeedsInstall(Segment segment, Header snapshot, string partial)
    {
        // Revisions use different filenames. Compare with the authoritative destination for this number.
        var target = new Store(segment.Destination);
        var install = true;
        foreach (var (path, file) in target.LatestSegments(segment.Category, segment.Source, segment.StreamId))
        {
            DatabaseSnapshot.CheckDestination(path);
            using var db = SegmentDb.Open(path, immutable: true);
            var previous = Identity(db, segment, file);
            if (previous.Host != snapshot.Host)
                throw new InvalidDataException($"目标流的主机身份不符：{path}");
            if (file.SegmentNo != segment.File.SegmentNo) continue;
            if (file.Month != segment.File.Month)
                throw new InvalidDataException($"目标分段的月份不符：{path}");
            var result = SegmentReplacement.Compare(previous.Version, snapshot.Version,
                () => SegmentReplacement.Digest(path), () => SegmentReplacement.Digest(partial));
            if (result.Action == ReplacementAction.Refuse)
                throw new InvalidDataException($"拒绝覆盖目标分段（{result.Reason}）：{path}");
            install = result.Action == ReplacementAction.Install;
        }
        return install;
    }

    private static Header Identity(SqliteConnection db, Segment segment, SegmentFileName file)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT sealed_at,coalesce(seq_max,0),write_version,platform,hardware_uuid,machine_guid
            FROM _segment WHERE category=$category AND source=$source AND stream_id=$id
            AND segment_no=$number AND revision=$revision AND (SELECT count(*) FROM _segment)=1
            """;
        cmd.Parameters.AddWithValue("$category", segment.Category);
        cmd.Parameters.AddWithValue("$source", segment.Source);
        cmd.Parameters.AddWithValue("$id", segment.StreamId);
        cmd.Parameters.AddWithValue("$number", file.SegmentNo);
        cmd.Parameters.AddWithValue("$revision", file.Revision);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw new InvalidDataException($"_segment 与分段路径不符：{db.DataSource}");
        return new(new(file.Revision, !row.IsDBNull(0), row.GetInt64(1), row.GetInt64(2)),
            new(row.GetString(3), row.Text(4), row.Text(5)));
    }

    private sealed record ExportResult(string Store, string Destination, List<SegmentResult> Segments);
    private sealed record SegmentResult(string Category, string Source, [property: JsonPropertyName("stream")] string StreamId,
        string Segment, string Status, long? Bytes, string? Detail);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
    [JsonSerializable(typeof(ExportResult))]
    private sealed partial class ExportJson : JsonSerializerContext;
}
