using System.CommandLine;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Cli.Day;
using Orisumi.Core;

namespace Orisumi.Cli.Migrate;

internal static class MigrateV5Command
{
    internal static Command Create(Option<string?> store, TextWriter output)
    {
        var dry = new Option<bool>("--dry-run") { Description = "在暂存目录执行转换与校验，保留原存储布局。" };
        var includeForeign = new Option<bool>("--include-foreign") { Description = "同时迁移非本机采集的 v5 副本（默认仅迁移本机来源，避免多设备封存同一库导致同步摘要冲突）。" };
        var v5 = new Command("v5", "将 v5 数据转换为封存分段，并归档原文件。") { dry, includeForeign };
        v5.SetAction(args => Run(new Store(args.GetValue(store) ?? Instance.DefaultRoot()), args.GetValue(dry), args.GetValue(includeForeign), output));
        return new Command("migrate", "导入旧版本的数据。") { v5 };
    }

    private static int Run(Store store, bool dry, bool includeForeign, TextWriter output)
    {
        var journalPath = Path.Combine(store.ArchiveRoot, ".v5-migrate-journal.json");
        if (!dry && File.Exists(journalPath))
            ResumeJournal(store, journalPath);

        var observations = Path.Combine(store.Root, "observations");
        var titles = Path.Combine(store.Root, "rules", "titles.json");
        CheckPath(store, observations);
        CheckPath(store, titles);
        string[] Inputs() => Directory.Exists(observations) ? Directory.EnumerateDirectories(observations).SelectMany(dir =>
        {
            CheckPath(store, dir);
            return Directory.EnumerateFiles(dir, "*.sqlite");
        }).Order(StringComparer.Ordinal).ToArray() : [];
        var inputs = Inputs();
        var haveTitles = File.Exists(titles);
        var results = new List<MigrationSource>();
        var skippedForeign = new List<SkippedForeign>();
        if (inputs.Length == 0 && !haveTitles) return Report("无 v5 数据需要迁移");

        var thisHost = HostIdentity.Read();
        var hadArchive = Directory.Exists(store.ArchiveRoot);
        var stage = new Store(Path.Combine(store.ArchiveRoot, ".v5-migrate-" + Guid.NewGuid().ToString("N")));
        var originals = Path.Combine(store.ArchiveRoot, "v5");
        var moves = new List<PlannedMove>();
        var fingerprints = new Dictionary<string, string?>();
        CheckPath(store, stage.Root);
        Directory.CreateDirectory(stage.Root);
        var committedJournal = false;
        try
        {
            foreach (var path in inputs)
            {
                var source = Path.GetFileName(Path.GetDirectoryName(path))!;
                var id = Path.GetFileNameWithoutExtension(path);
                var schema = source switch
                {
                    "macos" or "windows" => DesktopSchema.For(source),
                    "browser" => BrowserSchema.Schema,
                    "claude" => ClaudeSchema.Schema,
                    "codex" => CodexSchema.Schema,
                    "sync" => SyncSchema.Schema,
                    _ => throw new InvalidDataException($"无法迁移来源 {source}"),
                };
                // Open a private copy, including any uncheckpointed transactions. Even SQLite's
                // shared-memory files and rollback recovery are confined to staging.
                var copy = Path.Combine(stage.Root, "input.sqlite");
                foreach (var suffix in new[] { "", "-wal", "-journal" })
                {
                    CheckPath(store, path + suffix);
                    fingerprints[path + suffix] = Hash(path + suffix);
                    if (fingerprints[path + suffix] == null) continue;
                    File.Copy(path + suffix, copy + suffix);
                    Store.SetReadOnly(copy + suffix, false);
                    if (Hash(copy + suffix) != fingerprints[path + suffix]) throw new IOException($"迁移期间文件已更改：{path}");
                }
                var migrated = false;
                using (var db = DatabaseSnapshot.Open(copy, SqliteOpenMode.ReadWrite))
                {
                    using var check = db.CreateCommand();
                    if (check.Scalar("PRAGMA integrity_check") is not "ok" || check.Scalar("PRAGMA foreign_key_check") != null)
                        throw new InvalidDataException($"源数据库完整性校验失败：{path}");
                    var data = new V5Database(db);
                    var identities = data.Rows("database_identity", required: true).ToArray();
                    if (identities is not [var identity] || identity.Key("database_id") != id ||
                        identity.Text("platform") is not ("macos" or "windows")) throw new InvalidDataException($"v5 库身份无效：{path}");
                    var dbHost = new DatabaseHost(identity.Key("platform"), identity.Text("hardware_uuid"), identity.Text("machine_guid"));
                    if (!includeForeign && !IsAuthoritativeOrigin(thisHost, dbHost))
                    {
                        skippedForeign.Add(new(source, id, dbHost.Platform!, Path.Combine(originals, Path.GetRelativePath(store.Root, path))));
                    }
                    else
                    {
                        CheckStream(schema.Category, schema.Source, id);
                        var builder = new V5SegmentBuilder(stage, schema, id, dbHost,
                            identity.Number("created_at_utc_ms") ?? new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds());
                        try
                        {
                            data.Convert(source, builder);
                            builder.Finish();
                        }
                        catch (KeyNotFoundException error)
                        {
                            throw new InvalidDataException($"源库引用缺少必要数据：{path}：{error.Message}", error);
                        }
                        migrated = true;
                    }
                }
                DatabaseSnapshot.DeletePartial(copy);
                if (migrated) AddStream(schema, id, path);
            }
            if (haveTitles)
            {
                fingerprints[titles] = Hash(titles);
                var json = File.ReadAllText(titles);
                DayTitles.Parse(json);
                var id = Guid.NewGuid().ToString("N");
                CheckStream("statements", "statements", id);
                var at = new DateTimeOffset(File.GetLastWriteTimeUtc(titles)).ToUnixTimeMilliseconds();
                var builder = new V5SegmentBuilder(stage, StatementsSchema.Schema, id, new(thisHost.Platform, thisHost.HardwareUuid, thisHost.MachineGuid), at);
                builder.Register([1L, at, at, at, "completed", null, "v5", null, null]);
                builder.Add(1, at, 0, round => round.WriteState("statement", "rule/titles", "set", at, "v5",
                    new Dictionary<string, object?> { ["kind"] = "title_rules", ["body_json"] = json }));
                builder.Finish();
                AddStream(StatementsSchema.Schema, id, titles);
            }
            if (Directory.Exists(observations)) Archive(observations, true);
            if (haveTitles) Archive(titles, false);
            var current = Path.Combine(store.State, "current");
            CheckPath(store, current);
            if (Directory.Exists(current))
                foreach (var path in Directory.EnumerateFiles(current, "*.json").Where(p => !Path.GetFileName(p).StartsWith("v6.", StringComparison.Ordinal)))
                    Archive(path, false);
            if (!inputs.SequenceEqual(Inputs()) || haveTitles != File.Exists(titles) || fingerprints.Any(f => f.Value != Hash(f.Key)))
                throw new IOException("迁移期间 v5 数据已更改。");
            if (!dry)
            {
                foreach (var (category, source, stream) in stage.AllSegmentStreams()) CheckStream(category, source, stream);
                // Persist the move plan before moving streams so an interrupted install can cleanly resume on retry.
                var journal = new MigrationJournal(stage.Root, moves);
                var tmpJournal = journalPath + ".tmp";
                File.WriteAllText(tmpJournal, JsonSerializer.Serialize(journal, MigrationJson.Default.MigrationJournal));
                AtomicFile.Replace(tmpJournal, journalPath);
                committedJournal = true;
                ExecuteMoves(moves, rollbackOnFailure: true);
                File.Delete(journalPath);
                committedJournal = false;
            }
            return Report(dry ? "校验通过" : "已迁移");
        }
        finally
        {
            if (!committedJournal)
            {
                if (Directory.Exists(stage.Root)) DirectoryPaths.DeleteTreeWithSegments(new DirectoryInfo(stage.Root));
                if (!hadArchive && Directory.Exists(store.ArchiveRoot) && !Directory.EnumerateFileSystemEntries(store.ArchiveRoot).Any())
                    Directory.Delete(store.ArchiveRoot);
            }
        }

        void CheckStream(string category, string source, string id)
        {
            var target = store.StreamDirectory(category, source, id);
            CheckPath(store, target);
            if (store.IsSegmentStreamPointedTo(category, source, id)) throw new InvalidDataException($"当前指针仍引用目标流：{target}");
            if (File.Exists(target) || Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                throw new InvalidDataException($"目标流已存在：{target}");
        }
        void AddStream(StreamSchema schema, string id, string original)
        {
            var segments = stage.Segments(schema.Category, schema.Source, id).ToArray();
            var stageDir = stage.StreamDirectory(schema.Category, schema.Source, id);
            var targetDir = store.StreamDirectory(schema.Category, schema.Source, id);
            moves.Add(new(stageDir, targetDir, true));
            results.Add(new(schema.Source, id, segments.Length, segments.Sum(s => new FileInfo(s.Path).Length),
                Path.Combine(originals, Path.GetRelativePath(store.Root, original))));
        }
        void Archive(string from, bool directory)
        {
            var to = Path.Combine(originals, Path.GetRelativePath(store.Root, from));
            CheckPath(store, from);
            CheckPath(store, to);
            if (File.Exists(to) || Directory.Exists(to)) throw new IOException($"归档目标已存在：{to}");
            moves.Add(new(from, to, directory));
        }
        int Report(string message)
        {
            output.WriteLine(JsonSerializer.Serialize(new MigrationReport(dry, message, results, skippedForeign), MigrationJson.Default.MigrationReport));
            return 0;
        }
    }

    private static bool IsAuthoritativeOrigin(HostIdentity local, DatabaseHost db)
    {
        if (db.Platform != local.Platform) return false;
        if (local.HardwareUuid == null && local.MachineGuid == null) return db.HardwareUuid == null && db.MachineGuid == null;
        return local.MatchesDatabase(db.Platform, db.HardwareUuid, db.MachineGuid);
    }

    private static void ResumeJournal(Store store, string journalPath)
    {
        var journal = JsonSerializer.Deserialize(File.ReadAllText(journalPath), MigrationJson.Default.MigrationJournal)
            ?? throw new InvalidDataException($"无效的迁移日志：{journalPath}");
        ExecuteMoves(journal.Moves, rollbackOnFailure: false);
        File.Delete(journalPath);
        if (Directory.Exists(journal.StageRoot)) DirectoryPaths.DeleteTreeWithSegments(new DirectoryInfo(journal.StageRoot));
    }

    private static void ExecuteMoves(List<PlannedMove> moves, bool rollbackOnFailure)
    {
        var done = new List<PlannedMove>();
        try
        {
            foreach (var move in moves)
            {
                if (move.Directory)
                {
                    if (!Directory.Exists(move.From) && Directory.Exists(move.To)) continue;
                    // Remove empty pre-existing destination directory before atomic Directory.Move.
                    if (Directory.Exists(move.To) && !Directory.EnumerateFileSystemEntries(move.To).Any())
                        Directory.Delete(move.To);
                    Directory.CreateDirectory(Path.GetDirectoryName(move.To)!);
                    Directory.Move(move.From, move.To);
                }
                else
                {
                    if (!File.Exists(move.From) && File.Exists(move.To)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(move.To)!);
                    File.Move(move.From, move.To);
                }
                done.Add(move);
            }
        }
        catch
        {
            if (rollbackOnFailure)
            {
                for (var i = done.Count - 1; i >= 0; i--)
                {
                    var move = done[i];
                    try
                    {
                        if (move.Directory) Directory.Move(move.To, move.From);
                        else File.Move(move.To, move.From);
                    }
                    catch { /* Best-effort rollback of remaining moves; journal stays on disk for recovery. */ }
                }
            }
            throw;
        }
    }

    private static string? Hash(string path)
    {
        if (!File.Exists(path)) return null;
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static void CheckPath(Store store, string path)
    {
        for (var part = Path.TrimEndingDirectorySeparator(path); part != store.Root; part = Path.GetDirectoryName(part)!)
            if (part == null || new FileInfo(part).LinkTarget != null) throw new IOException($"迁移路径包含符号链接：{path}");
    }
}

internal sealed record PlannedMove(string From, string To, bool Directory);
internal sealed record MigrationJournal(string StageRoot, List<PlannedMove> Moves);
internal sealed record MigrationSource(string Source, string StreamId, int Segments, long Bytes, string ArchivePath);
internal sealed record SkippedForeign(string Source, string StreamId, string Platform, string ArchivePath);
internal sealed record MigrationReport(bool DryRun, string Message, List<MigrationSource> Sources, List<SkippedForeign> SkippedForeign);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(MigrationReport))]
[JsonSerializable(typeof(MigrationJournal))]
internal sealed partial class MigrationJson : JsonSerializerContext;
