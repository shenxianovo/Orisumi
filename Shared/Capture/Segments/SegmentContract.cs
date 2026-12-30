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
        cmd.CommandText = "SELECT contract_version,category,source FROM _segment";
        using var row = cmd.ExecuteReader();
        if (!row.Read() || row.GetValue(0) is not long version)
            throw new InvalidDataException($"缺少分段契约：{path}");
        CheckVersion(version, path);
        CheckDeclarations(db, path, row.GetString(1), row.GetString(2), transaction);
    }

    // Contract 5 predates these changes. Match only the affected declarations, not the full schema hash.
    internal static void CheckDeclarations(SqliteConnection db, string path, string category, string source,
        SqliteTransaction? transaction = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        switch (category, source)
        {
            case ("statements", "statements"):
                if (cmd.Scalar("""
                    SELECT 1 FROM _kinds WHERE name='statement' AND observation='sampled' AND identity_scope='global'
                      AND EXISTS (SELECT 1 FROM _fields WHERE kind='statement' AND name='version')
                    """) == null) throw Legacy("statement");
                break;
            case ("facts", "x" or "bilibili"):
                cmd.CommandText = "SELECT kind,name FROM _fields WHERE name IN ('started_at','following')";
                using (var rows = cmd.ExecuteReader())
                    while (rows.Read())
                    {
                        var kind = rows.GetString(0);
                        var field = rows.GetString(1);
                        if (V8FieldName(source, kind, field) != field) throw Legacy($"{kind}.{field}");
                    }
                break;
            case ("facts", "antigravity"):
                if (cmd.Scalar("SELECT description FROM _fields WHERE kind='step' AND name='input_tokens'") is string description &&
                    NeedsTokenMigration(description)) throw Legacy("step.input_tokens");
                break;
        }

        MigrationRequiredException Legacy(string name) =>
            new($"旧分段声明 {source}.{name}（{path}）。迁移步骤见 orisumi-dev dev migrate-v8 --help");
    }

    internal static bool NeedsTokenMigration(string description) =>
        !description.Contains("包含缓存读取", StringComparison.Ordinal);

    internal static string V8FieldName(string source, string table, string field)
    {
        if (source == "bilibili" && table == "follow" && field == "following") return "present";
        if (field != "started_at") return field;
        return (source, table) switch
        {
            ("x", "account_metrics" or "post_metrics" or "people_read") => "requested_at",
            ("x" or "bilibili", "follow" or "engagement" or "folder" or "folder_item" or "action" or "list_read") => "requested_at",
            _ => field
        };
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
