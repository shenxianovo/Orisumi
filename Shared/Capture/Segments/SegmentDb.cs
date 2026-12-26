using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;

namespace Orisumi.Capture.Segments;

internal static class SegmentDb
{
    internal static readonly AsyncLocal<CancellationToken> ReadCancellation = new();

    // SQLite must roll back an interrupted VACUUM before it can read the committed metadata.
    internal static SqliteConnection Inspect(string path) => Open(path, writable: File.Exists(path + "-journal"));

    internal static SqliteConnection Open(string path, bool writable = false, bool immutable = false)
    {
        var token = writable ? default : ReadCancellation.Value;
        token.ThrowIfCancellationRequested();
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(Path.GetFullPath(path)).AbsoluteUri + (immutable ? "?immutable=1" : ""),
            Mode = writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 3
        }.ToString());
        try
        {
            db.Open();
            if (token.CanBeCanceled)
                SQLitePCL.raw.sqlite3_progress_handler(db.Handle, 10_000,
                    static state => ((CancellationToken)state!).IsCancellationRequested ? 1 : 0, token);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    internal static string Identifier(string name)
    {
        if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ArgumentException($"Invalid SQL identifier: {name}");
        return "\"" + name + "\"";
    }

    internal static Dictionary<string, (string Type, bool NotNull, int PrimaryKey, int Hidden)> Columns(SqliteConnection db, string name)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA table_xinfo({Identifier(name)})";
        using var rows = cmd.ExecuteReader();
        var columns = new Dictionary<string, (string, bool, int, int)>();
        while (rows.Read()) columns.Add(rows.GetString(1), (rows.GetString(2), rows.GetBoolean(3), rows.GetInt32(5), rows.GetInt32(6)));
        return columns;
    }

    internal static (string Table, string From, string To, string OnUpdate, string OnDelete, string Match)[] ForeignKeys(SqliteConnection db, string name)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA foreign_key_list({Identifier(name)})";
        using var rows = cmd.ExecuteReader();
        var list = new List<(string Table, string From, string To, string OnUpdate, string OnDelete, string Match)>();
        while (rows.Read())
            list.Add((rows.GetString(2), rows.GetString(3), rows.Text(4) ?? "", rows.GetString(5), rows.GetString(6), rows.GetString(7)));
        list.Sort();
        return list.ToArray();
    }

    internal static long? Number(this SqliteDataReader r, int index) => r.IsDBNull(index) ? null : r.GetInt64(index);
    internal static string? Text(this SqliteDataReader r, int index) => r.IsDBNull(index) ? null : r.GetString(index);
    internal static string[] Names(string? list) => string.IsNullOrEmpty(list) ? [] : list.Split(',');

    internal static void Transaction(this SqliteConnection db, Action<SqliteCommand> write)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        write(cmd);
        tx.Commit();
    }
}
