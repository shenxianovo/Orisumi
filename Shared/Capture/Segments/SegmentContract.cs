using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Capture.Segments;

public sealed class MigrationRequiredException(string reason) :
    IOException($"{reason}。请先停止采集和同步，迁移原有数据或使用匹配的程序。");

public static class SegmentContract
{
    public const int Version = 5;

    internal static void CheckVersion(long version, string path)
    {
        if (version != Version)
            throw new MigrationRequiredException($"分段契约不匹配（需要 {Version}，实际 {version}）：{path}");
    }

    public static void Check(SqliteConnection db, string path, SqliteTransaction? transaction = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        if (cmd.Scalar("SELECT contract_version FROM _segment") is not long version)
            throw new InvalidDataException($"缺少分段契约：{path}");
        CheckVersion(version, path);
    }

    // A restored export may have no current pointers. Only the newest revision of each segment is live.
    public static void RequireCurrent(Store store, bool recoverJournals = true)
    {
        foreach (var (category, source, stream) in store.AllSegmentStreams())
        foreach (var (path, _) in store.LatestSegments(category, source, stream))
        {
            using var db = recoverJournals ? SegmentDb.Inspect(path) : SegmentDb.Open(path);
            Check(db, path);
        }
    }
}
