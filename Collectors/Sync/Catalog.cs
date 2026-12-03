using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

internal sealed class Refusal(string reason) : IOException(reason);

internal static class Catalog
{
    internal static Entry[] Read(Store store)
    {
        var entries = new List<Entry>();
        foreach (var source in store.Sources())
        {
            var directory = store.Observations(source);
            if (LinkedDirectory(directory)) continue;
            foreach (var path in store.Databases(source))
            {
                if (new FileInfo(path).LinkTarget is not null) continue;
                // One unreadable database is not offered; it does not hold back the others. capture coverage reports it.
                try
                {
                    using var db = DatabaseSnapshot.Open(path, SqliteOpenMode.ReadOnly);
                    using var tx = db.BeginTransaction(deferred: true);
                    var identity = DatabaseHost.Read(db, tx);
                    if (identity.DatabaseId is null || identity.Platform is null) continue;
                    var id = Path.GetFileNameWithoutExtension(path);
                    if (identity.DatabaseId != id) continue;
                    entries.Add(new(source, id, identity.Platform, identity.HardwareUuid, identity.MachineGuid,
                        ReadProgress(db, tx), new FileInfo(path).Length));
                }
                catch (Exception error) when (error is SqliteException or IOException or InvalidDataException) { }
            }
        }
        return entries.ToArray();
    }

    internal static Progress? ReadProgress(SqliteConnection db, SqliteTransaction? transaction = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        if (cmd.Scalar("SELECT 1 FROM sqlite_schema WHERE type='table' AND name='capture_runs'") is null) return null;
        cmd.CommandText = """
            SELECT MAX(run_id), MAX(MAX(COALESCE(stopped_at_utc_ms,confirmed_until_utc_ms),
                                        COALESCE(confirmed_until_utc_ms,stopped_at_utc_ms))) FROM capture_runs
            """;
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return reader.IsDBNull(0) ? null : new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1));
    }

    // False skips without a record: an equal revision, or this host's own database offered back by a peer that holds a
    // copy, which every two-way session does. Other exclusions have a recorded reason.
    internal static bool Want(Store store, HostIdentity host, Entry entry)
    {
        if (entry.Source.Length == 0 || !entry.Source.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_') ||
            entry.DatabaseId.Length != 32 || !entry.DatabaseId.All(char.IsAsciiHexDigitLower))
            throw new Refusal("Invalid source or database ID");
        if (entry.Identity.IsThisHost(host)) return false;
        if (store.IsPointedTo(entry.DatabaseId)) throw new Refusal("Database has a current pointer");
        var path = store.Database(entry.Source, entry.DatabaseId);
        if (LinkedDirectory(store.Observations(entry.Source))) throw new Refusal("Linked observations directory");
        try { DatabaseSnapshot.CheckDestination(path); }
        catch (IOException error) { throw new Refusal(error.Message); }
        if (!File.Exists(path)) return true;
        using var local = DatabaseSnapshot.OpenStandalone(path);
        var identity = DatabaseHost.Read(local);
        if (identity.IsThisHost(host)) throw new Refusal("Local database belongs to this host");
        if (identity != entry.Identity) throw new Refusal("Different database identity");
        var progress = ReadProgress(local);
        var comparison = Comparer<Progress>.Default.Compare(entry.Progress, progress);
        if (comparison < 0) throw new Refusal("Older revision");
        return comparison > 0;
    }

    private static bool LinkedDirectory(string source) => new DirectoryInfo(source).LinkTarget is not null ||
        Directory.GetParent(source)!.LinkTarget is not null;
}
