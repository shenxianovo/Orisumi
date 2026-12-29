using System.CommandLine;
using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Collectors.Antigravity;
using Orisumi.Core;
using Orisumi.Dev;

internal static class MigrateV8Checks
{
    private static readonly DateOnly Month = new(2026, 1, 1);
    private const long Now = 1767225600000;

    internal static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-migrate-v8-");
        try { Exercise(temp); }
        finally { DeleteFixture(temp); }
    }

    private static void Exercise(DirectoryInfo temp)
    {
        var source = new Store(temp.CreateSubdirectory("source").FullName);
        var extra = new Store(temp.CreateSubdirectory("extra").FullName);
        var staging = new Store(Path.Combine(temp.FullName, "products"));
        var manifest = Path.Combine(temp.FullName, "plan.json");
        var root = new RootCommand { MigrateV8Command.Create() };
        void RunCommand(params string[] args)
        {
            var result = root.Parse(["migrate-v8", .. args]);
            Check(result.Invoke(new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0, string.Join(' ', args));
        }
        void Plan() => RunCommand("plan", "--store", source.Root, "--out", manifest, "--extra-store", extra.Root);
        void Apply(Store target, string mode) =>
            RunCommand("apply", "--plan", manifest, "--out-dir", staging.Root, "--store", target.Root, mode);

        Incremental(temp, RunCommand);
        const string x = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string bili = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string first = "11111111111111111111111111111111";
        const string second = "22222222222222222222222222222222";
        var (stream, hot, version) = Hot(source, temp.FullName);
        var older = Site(XSchema.Schema, ancient: true);
        var old = Site(XSchema.Schema);
        Seed(source, older, x, 1, 6, """
            INSERT INTO follow(seq,obs,run,at,key,op,present) VALUES(1,1,1,100,'x','set',1)
            """, 1);
        const string xRows = """
            INSERT INTO follow(seq,obs,run,at,key,op,present,started_at) VALUES(2,2,1,100,'x','set',0,86);
            INSERT INTO _confirmed VALUES(2,'started_at',98,100,1,0);
            INSERT INTO sync(seq,run,at,sync_id,trigger,browser_session,started_at,ended_at,urls_json,result)
                VALUES(3,1,100,'id','manual','session',77,95,'[]','empty');
            """;
        Seed(source, old, x, 2, 7, xRows, 3, min: 2);
        Seed(extra, old, x, 2, 8, xRows, 3, min: 2);
        Seed(source, Site(BilibiliSchema.Schema), bili, 1, 6, """
            INSERT INTO follow(seq,obs,run,at,key,op,following,started_at,unknown,cleared) VALUES
                (1,1,1,100,'a','set',1,91,NULL,NULL),
                (2,2,1,100,'b','set',NULL,NULL,'["following"]','started_at');
            INSERT INTO _confirmed VALUES(1,'following',97,100,1,0);
            INSERT INTO playback(seq,run,at,account,play_id,browser_session,tab_id,started_at,ended_at,from_ms,to_ms,rate,muted,visible,"end")
                VALUES(3,1,100,'a','id','s',3,87,95,0,8,1,0,1,'pause');
            INSERT INTO sync(seq,run,at,sync_id,trigger,browser_session,started_at,ended_at,urls_json,result)
                VALUES(4,1,100,'id','manual','s',82,97,'[]','empty');
            """, 4);

        var declaration = StatementsSchema.Schema.Kinds.Single();
        var legacy = new StreamSchema("statements", "statements", [declaration with
        {
            Observation = ObservationKind.Continuous, IdentityScope = IdentityScope.Device,
            Description = "legacy", Limitations = "", Fields = declaration.Fields.Where(f => f.Name != "version").ToArray()
        }]);
        Seed(source, legacy, first, 1, 1, """
            INSERT INTO statement(seq,obs,run,at,via,key,op,kind,body_json,note) VALUES
                (1,1,1,100,'manual','a','set','note','"first"','why'),
                (2,2,1,100,NULL,'b','set','note','"removed"',NULL)
            """, 2);
        Seed(source, legacy, second, 1, 3, """
            INSERT INTO statement(seq,obs,run,at,key,op,kind,body_json) VALUES
                (1,1,1,100,'a','set','note','"second"'),
                (2,2,1,100,'b','gone',NULL,NULL)
            """, 2);

        const string steps = "33333333333333333333333333333333";
        Seed(source, LegacySteps(), steps, 1, 1, """
            INSERT INTO step(seq,obs,run,at,key,op,input_tokens,cache_read_tokens)
                VALUES(1,1,1,100,'conv/0','set',10,3)
            """, 1);
        Seed(source, LegacySteps(), steps, 2, 1, """
            INSERT INTO step(seq,obs,run,at,key,op,cache_read_tokens,unknown) VALUES
                (2,2,1,100,'conv/0','set',5,NULL),
                (3,3,1,100,'conv/0','set',NULL,'cache_read_tokens,status');
            INSERT INTO _progress VALUES('cursor:conv','{"Present":false}')
            """, 3, min: 2);
        Seed(source, LegacySteps(), steps, 4, 1, """
            INSERT INTO step(seq,obs,run,at,key,op,input_tokens,cache_read_tokens) VALUES
                (4,4,1,100,'conv/0','set',NULL,8),(5,5,1,100,'conv/1','set',7,NULL)
            """, 5, min: 4);
        const string copied = "44444444444444444444444444444444";
        const string replicaRow = "INSERT INTO follow(seq,obs,run,at,key,op,present) VALUES(1,1,1,100,'y','set',1)";
        Seed(source, old, copied, 1, 1, replicaRow, 1);
        Seed(extra, XSchema.Schema, copied, 1, 2, replicaRow, 1);

        RunCommand("plan", "--store", source.Root, "--out", manifest, "--only-this-host");
        using (var local = JsonDocument.Parse(File.ReadAllText(manifest)))
            Check(local.RootElement.GetArrayLength() == 1 &&
                local.RootElement[0].GetProperty("key").GetProperty("streamId").GetString() == stream, "only local hot stream");
        RunCommand("plan", "--store", extra.Root, "--out", manifest, "--extra-store", source.Root);
        using (var reverse = JsonDocument.Parse(File.ReadAllText(manifest)))
            Check(reverse.RootElement.EnumerateArray().Single(i => i.GetProperty("key").GetProperty("streamId").GetString() == copied)
                .GetProperty("action").GetString() == "copy", "copy is also planned when the primary already has r2");
        Plan();
        RunCommand("rewrite", "--plan", manifest, "--out-dir", staging.Root);
        RunCommand("verify", "--plan", manifest, "--out-dir", staging.Root);
        var replica = extra.SegmentFile("facts", "x", copied, new(1, Month, 2));
        var stagedReplica = staging.SegmentFile("facts", "x", copied, new(1, Month, 2));
        Check(File.Exists(stagedReplica) && SegmentReplacement.Digest(stagedReplica) == SegmentReplacement.Digest(replica),
            "already migrated revision staged byte for byte");
        var staged = staging.SegmentFile("facts", "x", x, new(2, Month, 9));
        Check(File.Exists(staged) && new FileInfo(staged).IsReadOnly, "one sealed output beyond both revision histories");
        var stagedHot = staging.SegmentFile("facts", "antigravity", stream, new(1, Month, 2));
        var size = new FileInfo(stagedHot).Length;
        using (var append = File.Open(stagedHot, FileMode.Append)) append.WriteByte(1);
        try { Apply(source, "--all"); throw new Exception("installed damaged product"); }
        catch (InvalidDataException error) when (error.Message.Contains("Output mismatch")) { }
        Check(!Directory.Exists(source.ArchiveRoot), "all products checked before installation");
        using (var restore = File.OpenWrite(stagedHot)) restore.SetLength(size);

        var advanced = new Store(temp.CreateSubdirectory("advanced").FullName);
        var advancedPath = advanced.SegmentFile("facts", "antigravity", stream, new(1, Month));
        Directory.CreateDirectory(Path.GetDirectoryName(advancedPath)!);
        Store.CreateDatabaseFile(advancedPath);
        using (var input = SegmentDb.Open(hot))
        using (var copy = SegmentDb.Open(advancedPath, writable: true))
        using (var cmd = copy.CreateCommand())
        {
            input.BackupDatabase(copy);
            cmd.Execute("UPDATE _segment SET write_version=write_version+1");
        }
        try { Apply(advanced, "--all"); throw new Exception("replaced newer target writes"); }
        catch (InvalidDataException error) when (error.Message.Contains("Target advanced")) { }
        Check(File.Exists(advancedPath) && advanced.AllSegmentStreams().Count() == 1, "stale plan rejected before installs");
        Apply(extra, "--owned-only");
        Check(extra.AllSegmentStreams().Count() == 2 && extra.LatestSegments("facts", "x", x).Count == 2,
            "owned-only installs all planned segments in an existing stream");
        Apply(source, "--all");
        Apply(source, "--owned-only");
        var installed = source.LatestSegments("facts", "x", copied).Single();
        Check(installed.File.Revision == 2 && SegmentReplacement.Digest(installed.Path) == SegmentReplacement.Digest(replica),
            "install migrated r2 over r1");
        var sparse = source.SegmentFile("facts", "antigravity", steps, new(2, Month, 2));
        Check(Value(sparse, "SELECT input_tokens FROM step WHERE seq=2") is 15L, "cache-only patch across segments");
        Check(Value(sparse, "SELECT unknown FROM step WHERE seq=3 AND input_tokens IS NULL") is "cache_read_tokens,status,input_tokens",
            "unknown cache invalidates the previous total");
        Check(Value(sparse, """SELECT json_extract(value_json,'$.Inputs."0".Raw') FROM _progress""") is 10L,
            "cursor retains incomplete raw pair across segments");
        var gap = source.SegmentFile("facts", "antigravity", steps, new(4, Month, 2));
        Check(Value(gap, "SELECT count(*) FROM step WHERE input_tokens IS NULL AND unknown='input_tokens'") is 2L,
            "gap forgets earlier raw input and incomplete totals never expose raw values");
        var hotPath = source.SegmentFile("facts", "antigravity", stream, new(1, Month, 2));
        var pointer = Store.ReadSegmentPointer(source.SegmentPointerFile("facts", "antigravity"));
        Check(pointer?.FileName == Path.GetFileName(hotPath) && pointer.BaseBytes == new FileInfo(hotPath).Length &&
            !new FileInfo(hotPath).IsReadOnly, "writable revision and updated current pointer");
        var archive = source.SupersededSegmentFile("facts", "antigravity", stream, new(1, Month));
        Check(!File.Exists(hot) && !File.Exists(hot + "-wal") && !File.Exists(hot + "-shm") &&
            File.Exists(archive) && File.Exists(archive + "-wal") && File.Exists(archive + "-shm"), "WAL archive");
        Check(Value(hotPath, "SELECT write_version FROM _segment") is long actual && actual == version + 1 &&
            Value(hotPath, "PRAGMA journal_mode") is "delete", "one new write and a standalone hot database");
        Check(Value(hotPath, "SELECT group_concat(coalesce(input_tokens,'-'),',' ORDER BY seq) FROM step") is "13,15,25,-,-,16,-,-,9",
            "sparse inputs use raw values, forget unknown/gone, include WAL and checkpoint without raw_zstd");
        var firstX = source.SegmentFile("facts", "x", x, new(1, Month, 7));
        var lastX = source.SegmentFile("facts", "x", x, new(2, Month, 9));
        Check(Value(firstX, "SELECT count(*) FROM pragma_table_info('follow') WHERE name IN ('started_at','requested_at')") is 0L &&
            Value(firstX, "SELECT present FROM follow") is 1L, "old X has no request column added");
        Check(Value(lastX, "SELECT requested_at FROM follow") is 86L && Value(lastX, "SELECT started_at FROM sync") is 77L &&
            Value(lastX, "SELECT requested_at FROM _confirmed WHERE field='requested_at'") is 98L &&
            SegmentReplacement.Digest(lastX) == SegmentReplacement.Digest(extra.SegmentFile("facts", "x", x, new(2, Month, 9))),
            "same authoritative X bytes, preserved refresh and confirmation times");
        var b = source.SegmentFile("facts", "bilibili", bili, new(1, Month, 7));
        Check(Value(b, "SELECT present FROM follow WHERE requested_at=91") is 1L &&
            Value(b, "SELECT requested_at FROM _confirmed WHERE field='present'") is 97L &&
            Value(b, "SELECT unknown || ',' || cleared FROM follow WHERE seq=2") is "present,requested_at" &&
            Value(b, "SELECT started_at FROM playback") is 87L && Value(b, "SELECT started_at FROM sync") is 82L &&
            Value(b, "SELECT count(*) FROM pragma_table_info('action') WHERE name='operation'") is 0L, "Bilibili selective renames");
        var statement = source.SegmentFile("statements", "statements", second, new(1, Month, 4));
        Check(Value(statement, "SELECT version FROM statement WHERE op='gone'") is 100L &&
            Value(statement, "SELECT schema_hash FROM _segment") as string == StatementsSchema.Schema.SchemaHash,
            "deletion participates in version ordering");
        Plan();
        using var repeated = JsonDocument.Parse(File.ReadAllText(manifest));
        Check(repeated.RootElement.GetArrayLength() == 10 &&
            repeated.RootElement.EnumerateArray().All(i => i.GetProperty("action").GetString() == "skip"), "idempotent plan");
        RunCommand("rewrite", "--plan", manifest, "--out-dir", Path.Combine(temp.FullName, "second pass"));
        Check(Value(hotPath, "SELECT input_tokens FROM step WHERE seq=3") is 25L, "cache is included exactly once");
        using var writer = new SegmentStreamWriter(source.Root, AntigravitySchema.Schema, "new", clockUtcMs: () => Now);
        writer.Run(r => r.WriteCoverage("test", "snapshot", Now, Now, "complete"));
        Check(writer.CurrentPath == hotPath && Value(hotPath, "SELECT count(*) FROM _coverage") is 1L,
            "current stream resumes on new revision");
    }

    private static StreamSchema Site(StreamSchema current, bool ancient = false) => current with
    {
        Kinds = current.Kinds.Select(k => k with
        {
            Fields = k.Fields.Where(f => f.Name != "operation" && (f.Name != "requested_at" || !ancient && k.Name != "user"))
                .Select(f => f with
                {
                    Name = f.Name == "requested_at" ? "started_at" :
                        current.Source == "bilibili" && k.Name == "follow" && f.Name == "present" ? "following" : f.Name,
                    Description = f.Description.Replace("浏览器", "Chrome")
                }).ToArray()
        }).ToArray()
    };

    private static void Seed(Store store, StreamSchema schema, string id, int number, int revision, string rows, int max, int min = 1)
    {
        var path = store.SegmentFile(schema.Category, schema.Source, id, new(number, Month, revision));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Store.CreateDatabaseFile(path);
        using (var db = SegmentDb.Open(path, writable: true))
        using (var cmd = db.CreateCommand())
        {
            SegmentSchema.Create(cmd, schema);
            cmd.Execute("""
                INSERT INTO _segment VALUES(1,$p0,$p1,$p2,$p3,$p4,$p5,$p6,'windows','test',NULL,1,200,1,200,100,100,$p7,$p8,11)
                """, SegmentContract.Version, schema.Category, id, schema.Source, number, revision, schema.SchemaHash, min, max);
            cmd.Execute("INSERT INTO _runs(run,started_at) VALUES(1,1)");
            cmd.Execute(rows);
        }
        Store.SetReadOnly(path, true);
    }

    private static StreamSchema LegacySteps() => AntigravitySchema.Schema with
    {
        Kinds = AntigravitySchema.Schema.Kinds.Select(k => k with
        {
            Fields = k.Fields.Select(f => f.Name == "input_tokens" ? f with { Description = "旧输入" } : f).ToArray()
        }).ToArray()
    };

    private static void Incremental(DirectoryInfo temp, Action<string[]> run)
    {
        var root = temp.CreateSubdirectory("incremental").FullName;
        var home = temp.CreateSubdirectory("home").FullName;
        var dir = Directory.CreateDirectory(Path.Combine(home, "brain", "conv", ".system_generated", "logs"));
        var log = Path.Combine(dir.FullName, "transcript_full.jsonl");
        File.WriteAllText(log, """{"step_index":0,"type":"CHECKPOINT","input_tokens":10,"cache_read_tokens":3}""" + "\n");
        string path;
        using (var writer = new SegmentStreamWriter(root, AntigravitySchema.Schema, "fixture", clockUtcMs: () => Now))
        {
            AntigravityCollector.Capture(writer, home, true, null, default);
            path = writer.CurrentPath;
        }
        using (var db = SegmentDb.Open(path, writable: true))
        using (var cmd = db.CreateCommand())
        {
            cmd.Execute("UPDATE step SET input_tokens=10");
            cmd.Execute("UPDATE _progress SET value_json=json_remove(value_json,'$.Inputs') WHERE scope='cursor:conv'");
            cmd.Execute("UPDATE _fields SET description='旧输入' WHERE kind='step' AND name='input_tokens'");
            cmd.Execute("UPDATE _segment SET schema_hash=$p0", LegacySteps().SchemaHash);
        }
        var plan = Path.Combine(temp.FullName, "incremental.json");
        string[] options = ["--plan", plan, "--out-dir", Path.Combine(temp.FullName, "delta")];
        run(["plan", "--store", root, "--out", plan]);
        run(["rewrite", .. options]);
        // Keep headers, counts and sequence numbers intact. Only a row-by-row comparison detects these.
        using (var db = SegmentDb.Open(path, writable: true))
        using (var cmd = db.CreateCommand())
        {
            cmd.Execute("UPDATE step SET input_tokens=11");
            RejectVerification("Incorrect step tokens");
            cmd.Execute("UPDATE step SET input_tokens=10");
            var cursor = cmd.Scalar("SELECT value_json FROM _progress WHERE scope='cursor:conv'");
            cmd.Execute("UPDATE _progress SET value_json=json_remove(value_json,'$.StepHashes') WHERE scope='cursor:conv'");
            RejectVerification("Incorrect transcript cursor");
            cmd.Execute("UPDATE _progress SET value_json=$p0 WHERE scope='cursor:conv'", cursor);
        }
        void RejectVerification(string reason)
        {
            try { run(["verify", .. options]); }
            catch (InvalidDataException error) when (error.Message.Contains(reason)) { return; }
            throw new Exception("verification missed: " + reason);
        }
        run(["verify", .. options]);
        run(["apply", .. options, "--store", root]);
        File.AppendAllText(log, """{"step_index":0,"cache_read_tokens":5}""" + "\n");
        using var resumed = new SegmentStreamWriter(root, AntigravitySchema.Schema, "fixture", clockUtcMs: () => Now);
        AntigravityCollector.Capture(resumed, home, true, null, default);
        Check(Value(resumed.CurrentPath, "SELECT input_tokens FROM step WHERE cache_read_tokens=5") is 15L,
            "first incremental sparse patch after migration uses the rebuilt cursor");
    }

    private static (string Stream, string Path, long WriteVersion) Hot(Store store, string temp)
    {
        var legacy = LegacySteps();
        string stream, path;
        using (var writer = new SegmentStreamWriter(store.Root, AntigravitySchema.Schema, "old", clockUtcMs: () => Now))
            (stream, path) = (writer.StreamId, writer.CurrentPath);
        // Copy a committed WAL before the last connection checkpoints it. No writer is left open during apply.
        var snapshot = Path.Combine(temp, "wal-source.sqlite");
        File.Move(path, snapshot);
        using (var db = SegmentDb.Open(snapshot, writable: true))
        using (var cmd = db.CreateCommand())
        {
            cmd.Execute("PRAGMA journal_mode=WAL");
            cmd.Execute("UPDATE _fields SET description='旧输入' WHERE kind='step' AND name='input_tokens'");
            cmd.Execute("UPDATE _segment SET schema_hash=$p0", legacy.SchemaHash);
            cmd.Execute("""
                INSERT INTO step(seq,obs,run,at,key,op,input_tokens,cache_read_tokens,unknown,step_type) VALUES
                (1,1,1,100,'k','set',10,3,NULL,'CHECKPOINT'),(2,2,1,100,'k','set',NULL,5,NULL,NULL),
                (3,3,1,100,'k','set',20,NULL,NULL,NULL),(4,4,1,100,'k','set',NULL,NULL,'input_tokens',NULL),
                (5,5,1,100,'k','set',NULL,9,NULL,NULL),(6,6,1,100,'k','set',7,NULL,NULL,NULL),
                (7,7,1,100,'k','gone',NULL,NULL,NULL,NULL),(8,8,1,100,'k','set',NULL,6,NULL,NULL),
                (9,9,1,100,'k','set',3,NULL,NULL,NULL);
                UPDATE _segment SET seq_min=1,seq_max=9,observed_time_min=100,observed_time_max=100,write_version=write_version+1;
                """);
            foreach (var suffix in new[] { "", "-wal" })
            {
                using var input = new FileStream(snapshot + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var output = File.Create(path + suffix);
                input.CopyTo(output);
            }
        }
        Check(new FileInfo(path + "-wal").Length > 0, "nonempty WAL");
        return (stream, path, (long)Value(path, "SELECT write_version FROM _segment")!);
    }

    private static object? Value(string path, string sql)
    {
        using var db = SegmentDb.Open(path);
        using var cmd = db.CreateCommand();
        return cmd.Scalar(sql);
    }
}
