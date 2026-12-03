using Microsoft.Data.Sqlite;

namespace Orisumi.Capture.Storage;

public static class DatabaseSnapshot
{
    public static void CheckDestination(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException("目标库是符号链接。");
        if (File.Exists(path + "-journal") || File.Exists(path + "-wal") || File.Exists(path + "-shm"))
            throw new IOException("目标库仍有 SQLite 日志文件。");
    }

    public static void DeletePartial(string path)
    {
        File.Delete(path);
        File.Delete(path + "-journal");
        File.Delete(path + "-wal");
        File.Delete(path + "-shm");
    }

    // The destination was checked for journals. Reading its identity must not create WAL sidecars.
    public static SqliteConnection OpenStandalone(string path) =>
        Open(new Uri(Path.GetFullPath(path)).AbsoluteUri + "?immutable=1", SqliteOpenMode.ReadOnly);

    public static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 3,
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
