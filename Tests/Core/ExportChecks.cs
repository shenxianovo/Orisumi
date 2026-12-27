using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;

internal static class ExportChecks
{
    internal static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-export-");
        try
        {
            var store = new Store(Path.Combine(temp.FullName, "source"));
            var target = new Store(Path.Combine(temp.FullName, "snapshot's 中文"));
            var old = new Store(Path.Combine(temp.FullName, "old destination"));
            string foreignContract;
            using (var writer = new SegmentStreamWriter(old.Root, BrowserSchema.Schema, "fixture"))
                foreignContract = writer.CurrentPath;
            using (var db = Open(foreignContract)) Sql(db, $"UPDATE _segment SET contract_version={SegmentContract.Version + 1}");
            try { StoreExport.Write(store.Root, old.Root, TextWriter.Null); throw new Exception("unmigrated destination accepted"); }
            catch (MigrationRequiredException)
            {
                using var db = Open(foreignContract);
                Check((long)Sql(db, "SELECT contract_version FROM _segment")! == SegmentContract.Version + 1, "destination unchanged");
            }
            long now = 0;
            string sealedPath, hotPath;
            using (var writer = new SegmentStreamWriter(store.Root, BrowserSchema.Schema, "fixture", clockUtcMs: () => now))
            {
                writer.Run(r => r.WriteCoverage("tabs", "notify", now, now, "before"));
                sealedPath = writer.CurrentPath;
                now = new DateTimeOffset(1970, 2, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
                writer.Run(r => r.WriteCoverage("tabs", "notify", now, now, "after"));
                hotPath = writer.CurrentPath;
            }
            using (var statements = new SegmentStreamWriter(store.Root, StatementsSchema.Schema, "fixture"))
                statements.Run(r => r.WriteState("statement", "k", "set", now, "cli", new Dictionary<string, object?> { ["body_json"] = "123" }));
            using (var reading = new SegmentStreamWriter(store.Root, new("readings", "digest", []), "fixture"))
                reading.Run(r => r.WriteCoverage("digest", "analysis", now, now, "computed"));

            // Only the highest revision is authoritative, even when a superseded copy is unreadable.
            var coldName = SegmentFileName.Parse(Path.GetFileName(sealedPath))!.Value;
            var revision = Path.Combine(Path.GetDirectoryName(sealedPath)!, new SegmentFileName(coldName.SegmentNo, coldName.Month, 2).ToString());
            File.Copy(sealedPath, revision);
            Store.SetReadOnly(revision, false);
            using (var db = Open(revision)) Sql(db, "UPDATE _segment SET revision=2");
            Store.SetReadOnly(revision, true);
            Store.SetReadOnly(sealedPath, false);
            File.WriteAllText(sealedPath, "superseded");
            sealedPath = revision;

            var sealedHash = Hash(sealedPath);
            using var live = Open(hotPath);
            Sql(live, "PRAGMA wal_autocheckpoint=0");
            Sql(live, "PRAGMA wal_checkpoint(TRUNCATE)");
            var hotHash = Hash(hotPath);
            Sql(live, "INSERT INTO _progress VALUES ('in-wal','123')");
            Check(Hash(hotPath) == hotHash && new FileInfo(hotPath + "-wal").Length > 0, "fixture has uncheckpointed WAL");
            var rows = Export(0);
            Check(rows.Length == 4 && rows.Select(row => Text(row, "category")).Distinct().SequenceEqual(["facts", "statements", "readings"]),
                "all authoritative stream categories exported");
            foreach (var r in rows)
            {
                var file = FilePath(target, r);
                Check(Text(r, "status") == "exported" && r.GetProperty("detail").ValueKind == JsonValueKind.Null &&
                    r.GetProperty("bytes").GetInt64() == new FileInfo(file).Length, "report matches exported file");
                using var db = Open(file, SqliteOpenMode.ReadOnly);
                Check(Sql(db, "PRAGMA integrity_check") is "ok" && Sql(db, "PRAGMA journal_mode") is "delete", "standalone copy");
            }
            var coldCopy = Path.Combine(target.Root, Path.GetRelativePath(store.Root, sealedPath));
            var hotCopy = Path.Combine(target.Root, Path.GetRelativePath(store.Root, hotPath));
            Check(Hash(coldCopy) == sealedHash && new FileInfo(coldCopy).IsReadOnly, "sealed bytes and read-only mode");
            using (var db = Open(hotCopy)) Check(Sql(db, "SELECT value_json FROM _progress WHERE scope='in-wal'") is "123", "WAL snapshot");
            var backup = new Store(Path.Combine(store.Root, "backups", "fixture"));
            StoreExport.Backup(store, backup, default);
            Check(backup.AllSegmentStreams().Count() == 3 && rows.All(r => File.Exists(FilePath(backup, r))), "backup includes every stream");
            Sql(live, "UPDATE _progress SET value_json='456' WHERE scope='in-wal'");
            Export(0);
            using (var db = Open(hotCopy)) Check(Sql(db, "SELECT value_json FROM _progress WHERE scope='in-wal'") is "456", "atomic refresh");

            var link = Path.Combine(temp.FullName, "link");
            Directory.CreateSymbolicLink(link, store.Root);
            foreach (var path in new[] { store.Root, Path.Combine(store.Root, "inside"), Path.Combine(link, "inside") })
            {
                try { StoreExport.Write(store.Root, path, TextWriter.Null); throw new Exception("destination inside store accepted"); }
                catch (ArgumentException) { }
            }
            Directory.Delete(link);
            Check(!Directory.Exists(Path.Combine(store.Root, "inside")), "inside-store paths refused before creation");
            var empty = new Store(Path.Combine(temp.FullName, "empty"));
            Directory.CreateDirectory(empty.FactsRoot);
            Check(StoreExport.Write(empty.Root, empty.Root + "-copy", TextWriter.Null) == 0 && Instance.IsStore(empty.Root + "-copy"), "empty store export");

            var fileName = SegmentFileName.Parse(Path.GetFileName(hotPath))!.Value;
            string Fixture(char c)
            {
                var path = store.SegmentFile("facts", "browser", new string(c, 32), fileName);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                return path;
            }
            var corrupt = Fixture('a');
            File.WriteAllText(corrupt, "invalid sqlite");
            var mismatch = Fixture('b');
            File.Copy(hotCopy, mismatch);
            var before = (Hash(corrupt), Hash(mismatch));
            rows = Export(1);
            var failed = rows.Where(r => Text(r, "status") == "failed").ToArray();
            Check(failed.Length == 2 && failed.All(r => !File.Exists(FilePath(target, r)) && Text(r, "detail")?.Length > 0),
                "invalid and mismatched sources each report failure and leave no snapshot");
            Check(!Directory.EnumerateFiles(target.Root, "*.partial*", SearchOption.AllDirectories).Any() &&
                (Hash(corrupt), Hash(mismatch)) == before && Hash(sealedPath) == sealedHash && Hash(hotPath) == hotHash, "source bytes preserved");

            // Contract-corrupt segment (dangling FK where PRAGMA integrity_check is still 'ok') must fail and preserve existing target.
            var prevTargetHash = Hash(hotCopy);
            using (var fk = Open(hotPath))
            {
                Sql(fk, "PRAGMA foreign_keys=OFF; INSERT INTO _coverage(seq,run,scope,mode,start_at,end_at,evidence,detail) VALUES(999999,9999,'tabs','read',1,1,'read_failed','dangling');");
            }
            var fkRows = Export(1);
            Check(fkRows.Single(r => Text(r, "segment") == Path.GetFileName(hotPath) && Text(r, "stream_id") == Path.GetFileName(Path.GetDirectoryName(hotPath)))
                .GetProperty("status").GetString() == "failed" && Hash(hotCopy) == prevTargetHash,
                "contract-corrupt segment rejected by SegmentChecker without overwriting valid target");

            // Target directory symlink pointing back into source store must be refused.
            var parentOut = Path.Combine(temp.FullName, "outer");
            var liveInOuter = new Store(Path.Combine(parentOut, "live"));
            using (var w = new SegmentStreamWriter(liveInOuter.Root, BrowserSchema.Schema, "fixture"))
                w.Run(r => r.WriteCoverage("tabs", "notify", now, now, "ok"));
            var liveSeg = liveInOuter.LatestSegments("facts", "browser", liveInOuter.FactStreams("browser").Single()).Single().Path;
            var liveSegHash = Hash(liveSeg);
            Directory.CreateSymbolicLink(Path.Combine(parentOut, "facts"), liveInOuter.FactsRoot);
            using (var symOut = new StringWriter())
                Check(StoreExport.Write(liveInOuter.Root, parentOut, symOut) == 1 && Hash(liveSeg) == liveSegHash,
                    "symlinked target directory pointing into source store is refused");

            // Exporting a snapshot back into a live store must not replace the streams that store is writing.
            // Remove the unrelated corrupt fixtures so destination preflight succeeds and the per-stream guard is exercised.
            File.Delete(corrupt);
            File.Delete(mismatch);
            Sql(live, "UPDATE _progress SET value_json='789' WHERE scope='in-wal'");
            using (var back = new StringWriter())
            {
                Check(StoreExport.Write(target.Root, store.Root, back) == 1, back.ToString());
                using var report = JsonDocument.Parse(back.ToString());
                var refused = report.RootElement.GetProperty("segments").EnumerateArray().Where(r => Text(r, "status") == "failed").ToArray();
                Check(refused.Length > 0 && refused.All(r => Text(r, "detail")!.Contains("正在写入")), back.ToString());
            }
            using (var db = Open(hotPath)) Check(Sql(db, "SELECT value_json FROM _progress WHERE scope='in-wal'") is "789", "live hot segment kept");

            Console.WriteLine("PASS: hot WAL, sealed bytes, all categories, atomic refresh, backup, contract/symlink/live-store refusals");

            JsonElement[] Export(int expected)
            {
                using var output = new StringWriter();
                Check(StoreExport.Write(store.Root, target.Root, output) == expected, output.ToString());
                using var doc = JsonDocument.Parse(output.ToString());
                Check(Text(doc.RootElement, "store") == store.Root && Text(doc.RootElement, "destination") == target.Root, "report identifies stores");
                return doc.RootElement.GetProperty("segments").EnumerateArray().Select(r => r.Clone()).ToArray();
            }
        }
        finally { DirectoryPaths.DeleteTreeWithSegments(temp); }

        static string FilePath(Store store, JsonElement row) => store.SegmentFile(Text(row, "category")!, Text(row, "source")!,
            Text(row, "stream_id")!, SegmentFileName.Parse(Text(row, "segment")!)!.Value);
        static string? Text(JsonElement row, string name) => row.GetProperty(name).GetString();
        static SqliteConnection Open(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
            db.Open();
            return db;
        }
        static object? Sql(SqliteConnection db, string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }
        static string Hash(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
    }
}
