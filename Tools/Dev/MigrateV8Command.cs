using System.CommandLine;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static partial class MigrateV8Command
{
    internal static Command Create()
    {
        static Option<string> PathOption(string name, string description) =>
            new(name) { Required = true, Description = description };

        var store = PathOption("--store", "已停机的源库目录。");
        var output = PathOption("--out", "计划清单 JSON。");
        var extra = new Option<string>("--extra-store") { Description = "同一逻辑段的另一份库，取两端最新修订。" };
        var local = new Option<bool>("--only-this-host") { Description = "只计划本机采集的流。" };
        var plan = new Command("plan", "扫描 X、B 站、Antigravity 和声明分段。") { store, output, extra, local };
        plan.SetAction(result => Plan(result.GetRequiredValue(store), result.GetRequiredValue(output),
            result.GetValue(extra), result.GetValue(local)));

        var root = new Command("migrate-v8", "停采、停同步后离线迁移分段。") { plan };
        foreach (var (name, description) in new[]
        {
            ("rewrite", "生成或复制待安装的修订并写入 result.json。"),
            ("verify", "比对原段与新修订，校验段契约、行数、序号和声明胜者。"),
            ("apply", "安装已校验的修订并归档旧文件。默认仅安装目标库已有的流。")
        })
        {
            var manifest = PathOption("--plan", "计划清单 JSON。");
            var directory = PathOption("--out-dir", "新修订暂存目录。");
            var command = new Command(name, description) { manifest, directory };
            var target = PathOption("--store", "已停机的目标库目录。");
            var owned = new Option<bool>("--owned-only") { Description = "仅安装目标库已有的流（默认）。" };
            var all = new Option<bool>("--all") { Description = "也安装目标库未持有的流。" };
            if (name == "apply")
            {
                command.Add(target);
                command.Add(owned);
                command.Add(all);
            }
            command.SetAction(result =>
            {
                var file = result.GetRequiredValue(manifest);
                var staging = result.GetRequiredValue(directory);
                if (name == "rewrite") Rewrite(file, staging);
                else if (name == "verify") Verify(file, staging);
                else
                {
                    if (result.GetValue(owned) && result.GetValue(all))
                        throw new ArgumentException("--owned-only 与 --all 互斥。");
                    Apply(file, staging, result.GetRequiredValue(target), result.GetValue(all));
                }
            });
            root.Add(command);
        }
        return root;
    }

    private sealed record Key(string Category, string Source, string StreamId, int SegmentNo)
    {
        internal string PathIn(Store store, DateOnly month, int revision) =>
            store.SegmentFile(Category, Source, StreamId, new(SegmentNo, month, revision));
    }

    private sealed record Header(DatabaseHost Host, long CreatedAt, long? SealedAt, long? SeqMin, long? SeqMax,
        long? EventMin, long? EventMax, long? ObservedMin, long? ObservedMax, long WriteVersion, string SchemaHash)
    {
        internal SegmentVersion Version(int revision) => new(revision, SealedAt != null, SeqMax ?? 0, WriteVersion);
    }

    private sealed record Item(Key Key, DateOnly Month, string Input, int Revision, Header Before,
        string Action, int NewRevision, string SchemaHash)
    {
        internal Header After => Action != "rewrite" ? Before : Before with
        {
            SchemaHash = SchemaHash,
            WriteVersion = Before.SealedAt == null ? checked(Before.WriteVersion + 1) : Before.WriteVersion
        };
        internal string Output(Store store) => Key.PathIn(store, Month, NewRevision);
    }

    private sealed record TableStats(long Rows, long? SeqMin, long? SeqMax);
    private sealed record Product(Key Key, int Revision, string Sha256, string? SealedInputSha256,
        Dictionary<string, TableStats> Before, Dictionary<string, TableStats> After);
    private sealed record Summary(string PlanSha256, Product[] Products);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    private static T Read<T>(string path) where T : class =>
        JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json) ?? throw new InvalidDataException(path);

    private static void Publish(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            AtomicFile.Replace(temp, path);
        }
        finally { File.Delete(temp); }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private static bool Included(string category, string source) =>
        category == "facts" && source is "x" or "bilibili" or "antigravity" ||
        category == "statements" && source == "statements";

    private static Header Inspect(SqliteConnection db, Key key, int revision, bool legacyInput = false)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT platform,hardware_uuid,machine_guid,created_at,sealed_at,seq_min,seq_max,
                   event_time_min,event_time_max,observed_time_min,observed_time_max,write_version,schema_hash,
                   category,source,stream_id,segment_no,revision,contract_version FROM _segment
            """;
        using var row = cmd.ExecuteReader();
        Require(row.Read() && row.GetString(13) == key.Category && row.GetString(14) == key.Source &&
            row.GetString(15) == key.StreamId && row.GetInt64(16) == key.SegmentNo && row.GetInt64(17) == revision,
            $"Segment identity mismatch: {db.DataSource}");
        SegmentContract.CheckVersion(row.GetInt64(18), db.DataSource);
        if (!legacyInput) SegmentContract.CheckDeclarations(db, db.DataSource, key.Category, key.Source);
        var header = new Header(new(row.GetString(0), row.Text(1), row.Text(2)), row.GetInt64(3), row.Number(4),
            row.Number(5), row.Number(6), row.Number(7), row.Number(8), row.Number(9), row.Number(10), row.GetInt64(11), row.GetString(12));
        Require(!row.Read(), $"Multiple segment identities: {db.DataSource}");
        return header;
    }

    private static Header InspectInput(string path, Key key, int revision)
    {
        using var db = SegmentDb.Open(path);
        return Inspect(db, key, revision, legacyInput: true);
    }

    private static void Plan(string directory, string output, string? extraDirectory, bool localOnly)
    {
        Require(!output.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase), "Plan cannot overwrite a database");
        var store = new Store(directory);
        var extra = extraDirectory == null ? null : new Store(extraDirectory);
        Require(Directory.Exists(store.Root), $"Missing store: {directory}");
        if (extra != null) Require(Directory.Exists(extra.Root), $"Missing store: {extra.Root}");
        var host = HostIdentity.Read();
        var items = new List<Item>();
        foreach (var (category, source, stream) in store.AllSegmentStreams())
        {
            if (!Included(category, source)) continue;
            var local = store.LatestSegments(category, source, stream);
            var copies = extra?.LatestSegments(category, source, stream) ?? [];
            foreach (var replicas in local.Concat(copies).GroupBy(s => s.File.SegmentNo).OrderBy(g => g.Key))
            {
                var (path, file) = replicas.First();
                var key = new Key(category, source, stream, file.SegmentNo);
                var header = InspectInput(path, key, file.Revision);
                if (localOnly && !header.Host.WithLocalPointer(store, category, source, stream).IsThisHost(host)) continue;
                var needsCopy = copies.Count > 0 && replicas.Count() == 1;
                foreach (var copy in replicas.Skip(1))
                {
                    needsCopy |= file.Revision != copy.File.Revision;
                    var other = InspectInput(copy.Path, key, copy.File.Revision);
                    Require(file.Month == copy.File.Month && header.Host == other.Host && header.CreatedAt == other.CreatedAt,
                        $"Inconsistent replicas: {path}, {copy.Path}");
                    var comparison = SegmentReplacement.Compare(header.Version(file.Revision), other.Version(copy.File.Revision),
                        () => SegmentReplacement.Digest(path), () => SegmentReplacement.Digest(copy.Path));
                    Require(comparison.Reason != ReplacementRefusal.SealedDigestMismatch, $"Conflicting sealed copies: {path}");
                    if (comparison.Action == ReplacementAction.Install)
                        (path, file, header) = (copy.Path, copy.File, other);
                }
                using var db = SegmentDb.Open(path);
                var schema = SegmentSchema.Read(db, category, source);
                var hash = Target(schema).SchemaHash;
                var rewrite = hash != schema.SchemaHash || hash != header.SchemaHash;
                items.Add(new(key, file.Month, path, file.Revision, header, rewrite ? "rewrite" : needsCopy ? "copy" : "skip",
                    rewrite ? checked(file.Revision + 1) : file.Revision, hash));
            }
        }
        Publish(output, JsonSerializer.SerializeToUtf8Bytes(items, Json));
        Console.WriteLine($"{items.Count(i => i.Action == "rewrite")} rewrite, {items.Count(i => i.Action == "copy")} copy, {items.Count(i => i.Action == "skip")} skip");
    }

    private static Item[] LoadPlan(string path)
    {
        var items = Read<Item[]>(path);
        var keys = new HashSet<Key>();
        foreach (var item in items)
            Require(Included(item.Key.Category, item.Key.Source) && keys.Add(item.Key) && item.Revision > 0 &&
                (item.Action is "skip" or "copy" && item.NewRevision == item.Revision ||
                 item.Action == "rewrite" && item.NewRevision == checked(item.Revision + 1)), $"Invalid plan entry: {item.Key}");
        return items.OrderBy(i => i.Key.Category, StringComparer.Ordinal).ThenBy(i => i.Key.Source, StringComparer.Ordinal)
            .ThenBy(i => i.Key.StreamId, StringComparer.Ordinal).ThenBy(i => i.Key.SegmentNo).ToArray();
    }

    private static string ResultPath(Store staging) => Path.Combine(staging.Root, "result.json");

    private static void Rewrite(string plan, string directory)
    {
        var staging = new Store(directory);
        var items = LoadPlan(plan);
        // Reject a live store passed as --out-dir before publishing even the first revision.
        foreach (var item in items)
        {
            var (category, source, stream, number) = item.Key;
            Require(!staging.Segments(category, source, stream).Any(s => s.File.SegmentNo == number &&
                s.File.Revision != item.NewRevision), $"Staging directory contains another revision: {item.Key}");
        }
        var products = new List<Product>();
        var history = new TokenHistory();
        foreach (var item in items)
        {
            if (item.Key.Source == "antigravity") history.Begin(item);
            if (item.Action == "skip") continue;
            var path = item.Output(staging);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N");
            Store.CreateDatabaseFile(temp);
            try
            {
                if (item.Action == "copy")
                {
                    Require(!File.Exists(item.Input + "-journal") && new FileInfo(item.Input + "-wal") is not { Exists: true, Length: > 0 },
                        $"Cannot copy revision with pending journal: {item.Input}");
                    using var input = File.OpenRead(item.Input);
                    using var output = File.OpenWrite(temp);
                    input.CopyTo(output);
                }
                else
                {
                    using var source = SegmentDb.Open(item.Input);
                    using var copy = SegmentDb.Open(temp, writable: true);
                    source.BackupDatabase(copy);
                    Require(Inspect(copy, item.Key, item.Revision, legacyInput: true) == item.Before, $"Source changed: {item.Input}");
                    using var cmd = copy.CreateCommand();
                    Require(cmd.Scalar("PRAGMA journal_mode=DELETE") is "delete", $"Cannot leave WAL mode: {temp}");
                    Transform(copy, item, source, history);
                }
                Store.SetReadOnly(temp, item.Before.SealedAt != null);
                // A second rehearsal may reuse a byte-identical product, but cannot replace another revision.
                if (File.Exists(path))
                    Require(SegmentReplacement.Digest(temp) == SegmentReplacement.Digest(path), $"Staging conflict: {path}");
                else File.Move(temp, path);
                products.Add(CheckProduct(item, path));
            }
            finally
            {
                if (File.Exists(temp))
                {
                    Store.SetReadOnly(temp, false);
                    File.Delete(temp);
                }
            }
        }
        CheckHistory(items, staging);
        var result = new Summary(SegmentReplacement.Digest(plan), [.. products]);
        Publish(ResultPath(staging), JsonSerializer.SerializeToUtf8Bytes(result, Json));
        Console.WriteLine($"Staged {products.Count} segments");
    }
}
