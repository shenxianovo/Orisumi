using System.Text.Json.Nodes;
using System.Text;
using ZstdSharp;
using Microsoft.Data.Sqlite;
using Orisumi.Collectors.Codex;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Schemas;
using Orisumi.Core;

internal static class CodexIncrementalChecks
{
    internal static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("orisumi-codex-incremental-").FullName;
        var previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("CODEX_HOME", root);
        try
        {
            CheckDrift(root);
            CheckRealtime(root);
            CheckChatGpt(root);
            var store = Path.Combine(root, "store");
            const string filename = "rollout-2026-01-01T00-00-00-019b7a61-bc00-7111-8111-111111111111.jsonl";
            var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions/2026/01/01")).FullName;
            var rollout = Path.Combine(sessions, filename);
            using var source = Open(Path.Combine(root, "state_5.sqlite"));
            Execute(source, """
                CREATE TABLE threads(id TEXT PRIMARY KEY,name TEXT,archived INT,is_pinned INT);
                INSERT INTO threads VALUES('t','A',0,0);
                """);
            const string meta = """
                {"type":"session_meta","payload":{"id":"t","timestamp":"2026-01-01T00:00:00Z","cwd":"/work","source":"cli"}}
                """ + "\n";
            const string started = """
                {"type":"event_msg","payload":{"type":"task_started","turn_id":"turn","started_at":1767225600}}
                """ + "\n";
            File.WriteAllText(rollout, meta + started + Usage("first", 1) + "\n");
            CodexCollector.Capture(store);
            using var db = Open(TranscriptSegments.Latest(store, "codex")!);
            // Replacing a source file must not discard a new response at the same source line.
            File.WriteAllText(rollout, meta + started + Usage("second", 2) + "\n");
            CodexCollector.Capture(store);
            Check(Scalar(db, "SELECT COUNT(*) FROM usage") == 2,
                "A rewritten source line discarded a distinct response");
            Console.WriteLine("PASS: rewritten rollout preserves distinct responses");
            const string context = """{"type":"turn_context","payload":{"turn_id":"turn","model":"model-a"}}""";
            File.AppendAllText(rollout, context + "\n");
            CodexCollector.Capture(store);
            var offset = Scalar(db, "SELECT json_extract(value_json,'$.File.Offset') FROM _progress WHERE scope LIKE 'cursor:%'");
            var appended = Usage("third", 3) + "\n";
            File.AppendAllText(rollout, appended);
            var appendResult = CodexCollector.Capture(store);
            Check(Scalar(db, "SELECT json_extract(value_json,'$.File.Offset') FROM _progress WHERE scope LIKE 'cursor:%'") == offset + Encoding.UTF8.GetByteCount(appended), "Append cursor has the wrong boundary");
            Check(appendResult.Contains($", {Encoding.UTF8.GetByteCount(appended)} rollout bytes read "), "Append parsed more than appended bytes");
            Check(Text(db, "SELECT model FROM usage WHERE response_id='third'") == "model-a", "Incremental read lost turn model context");
            Check(CodexCollector.Capture(store).Contains(", 0 rollout bytes read "), "Unchanged file was parsed again");
            Check(Scalar(db, "SELECT COUNT(*) FROM _coverage WHERE scope='rollout'") == 0, "Normal appends emitted coverage rows");

            var partial = Usage("partial", 4);
            File.AppendAllText(rollout, partial[..(partial.Length/2)]);
            CodexCollector.Capture(store);
            Check(Scalar(db,"SELECT COUNT(*) FROM usage WHERE response_id='partial'")==0,"Incomplete line was imported");
            File.AppendAllText(rollout, partial[(partial.Length/2)..]);
            CodexCollector.Capture(store);
            Check(Scalar(db,"SELECT COUNT(*) FROM usage WHERE response_id='partial'")==0,"Unterminated line advanced cursor");
            File.AppendAllText(rollout, "\n");
            CodexCollector.Capture(store);
            Check(Scalar(db,"SELECT COUNT(*) FROM usage WHERE response_id='partial'")==1,"Completed residual line was lost");
            Console.WriteLine("PASS: append-only reads, persisted context, unchanged files and residual lines");

            var repeated = """
                {"type":"event_msg","payload":{"type":"item_completed","thread_id":"t","turn_id":"turn","item":{"type":"FutureItem","id":"repeat"}}}
                """ + "\n";
            File.AppendAllText(rollout, repeated + repeated + Usage("third", 3) + "\n");
            CodexCollector.Capture(store);
            Check(Scalar(db, "SELECT COUNT(*) FROM item WHERE item_id='repeat'") == 2, "Identical source events collapsed");
            Check(Scalar(db, "SELECT COUNT(*) FROM usage WHERE response_id='third'") == 1, "Response usage duplicated");
            var twoCopies = File.ReadAllText(rollout);
            File.WriteAllText(rollout, twoCopies.Replace(repeated + repeated, repeated, StringComparison.Ordinal));
            CodexCollector.Capture(store);
            File.AppendAllText(rollout, repeated);
            CodexCollector.Capture(store);
            Check(Scalar(db, "SELECT COUNT(*) FROM item WHERE item_id='repeat'") == 2, "Truncate and append duplicated a previously read occurrence");
            File.AppendAllText(rollout, repeated);
            CodexCollector.Capture(store);
            Check(Scalar(db, "SELECT COUNT(*) FROM item WHERE item_id='repeat'") == 3, "A new identical occurrence was lost");
            offset = Scalar(db, "SELECT json_extract(value_json,'$.File.Offset') FROM _progress WHERE scope LIKE 'cursor:%'");
            var archiveDirectory = Directory.CreateDirectory(Path.Combine(root, "archived_sessions")).FullName;
            var renamed = Path.Combine(archiveDirectory, filename);
            File.Move(rollout, renamed);rollout=renamed;
            CodexCollector.Capture(store);
            File.AppendAllText(rollout,Usage("moved",6)+"\n");
            var moved = CodexCollector.Capture(store);
            Check(moved.Contains($", {Encoding.UTF8.GetByteCount(Usage("moved", 6) + "\n")} rollout bytes read "), "Rename lost the byte cursor");
            Check(Scalar(db, "SELECT json_extract(value_json,'$.File.Offset') FROM _progress WHERE scope LIKE 'cursor:%'") > offset, "Append after rename did not advance the cursor");
            Check(Scalar(db, "SELECT COUNT(*) FROM _progress WHERE scope LIKE 'cursor:%'") == 1, "Move created a second rollout identity");
            Check(Text(db, "SELECT json_type(value_json,'$.s') FROM _progress WHERE scope LIKE 'seen:%'") == "text",
                "Packed file occurrence counters missing");
            Check(Text(db, "SELECT path FROM source_file WHERE kind='initial'") == Path.Combine(sessions, filename), "Original location missing");
            Check(Text(db, "SELECT path FROM source_file WHERE kind='moved'") == renamed, "Move location missing");

            var plain=File.ReadAllBytes(rollout);
            var archived = renamed + ".zst";
            var archivedBytes = plain.Concat(Encoding.UTF8.GetBytes(Usage("archive-eof", 7))).ToArray();
            using (var compressor = new Compressor()) File.WriteAllBytes(archived, compressor.Wrap(archivedBytes).ToArray());
            File.Delete(rollout);
            rollout = archived;
            var usages = Scalar(db, "SELECT COUNT(*) FROM usage");
            var events = Scalar(db, "SELECT COUNT(*) FROM item");
            CodexCollector.Capture(store);
            Check(Scalar(db, "SELECT COUNT(*) FROM usage") == usages + 1, "Archive replay failed to deduplicate or skipped its final record");
            Check(Scalar(db, "SELECT COUNT(*) FROM usage WHERE response_id='archive-eof'") == 1, "Final archive record is missing");
            Check(Scalar(db, "SELECT COUNT(*) FROM item") == events, "Archive replay duplicated rollout events");
            Check(CodexCollector.Capture(store).Contains(", 0 rollout bytes read "), "Unchanged archive was decoded again");
            var archiveOffset = Scalar(db, "SELECT json_extract(value_json,'$.File.Offset') FROM _progress WHERE scope LIKE 'cursor:%'");
            var compressed = File.ReadAllBytes(archived);
            File.WriteAllBytes(archived, compressed[..^1]);
            try { CodexCollector.Capture(store); throw new Exception("Truncated archive accepted"); } catch (Exception error) when (error is EndOfStreamException or InvalidDataException) { }
            Check(Scalar(db, "SELECT json_extract(value_json,'$.File.Offset') FROM _progress WHERE scope LIKE 'cursor:%'") == archiveOffset, "Failed archive decode advanced the cursor");
            Check(Scalar(db, "SELECT COUNT(*) FROM _coverage WHERE evidence='read_failed'") == 1, "Archive decode failure was not recorded");
            var newVersion = archivedBytes.Concat(Encoding.UTF8.GetBytes("\n" + Usage("archive-v2", 8))).ToArray();
            using (var compressor = new Compressor()) File.WriteAllBytes(archived, compressor.Wrap(newVersion).ToArray());
            CodexCollector.Capture(store);
            Check(Scalar(db, "SELECT COUNT(*) FROM usage") == usages + 2, "New archive version lost or duplicated usage");
            Check(Scalar(db, "SELECT COUNT(*) FROM item") == events, "New archive version duplicated rollout events");
            Console.WriteLine("PASS: repeated events, rename continuation and compressed archive replay");

            File.Delete(archived);
            rollout = Path.Combine(sessions, filename);
            File.WriteAllBytes(rollout, plain);
            CodexCollector.Capture(store);
            offset=Scalar(db,"SELECT json_extract(value_json,'$.File.Offset') FROM _progress WHERE scope LIKE 'cursor:%'");
            var valid=Usage("atomic",7)+"\n";
            File.AppendAllText(rollout,valid+"{\"type\":\"uncommitted\"}\n{\"type\":\"token_usage_record\", invalid}\n");
            try{CodexCollector.Capture(store);throw new Exception("Malformed event accepted");}catch(InvalidDataException){}
            Check(Scalar(db,"SELECT json_extract(value_json,'$.File.Offset') FROM _progress WHERE scope LIKE 'cursor:%'")==offset,"Failed batch advanced cursor");
            Check(Scalar(db,"SELECT COUNT(*) FROM usage WHERE response_id='atomic'")==0,"Failed batch left partial facts");
            Check(Scalar(db,"SELECT COUNT(*) FROM _coverage WHERE detail LIKE '%uncommitted%'")==0 &&
                Scalar(db,"SELECT COUNT(*) FROM _progress WHERE scope LIKE 'drift:%uncommitted%'")==0, "Failed batch left drift or dedup keys");
            Check(Scalar(db,"SELECT COUNT(*) FROM _coverage WHERE evidence='read_failed'")==2,"Failure coverage missing");
            File.WriteAllBytes(rollout,plain.Concat(Encoding.UTF8.GetBytes(valid)).ToArray());
            CodexCollector.Capture(store);
            Check(Scalar(db,"SELECT COUNT(*) FROM usage WHERE response_id='atomic'")==1,"Retry did not recover committed boundary");
            File.WriteAllText(rollout,meta + started + Usage("truncated",8)+"\n");
            CodexCollector.Capture(store);
            Check(Scalar(db,"SELECT COUNT(*) FROM usage WHERE response_id='truncated'")==1,"Truncated file was not reread");
            var replace=rollout+".replacement";File.WriteAllText(replace,meta + started + Usage("replaced",9)+"\n");File.Move(replace,rollout,true);
            CodexCollector.Capture(store);
            Check(Scalar(db,"SELECT COUNT(*) FROM usage WHERE response_id='replaced'")==1,"Replacement lost new response");
            File.Delete(rollout);
            CodexCollector.Capture(store);CodexCollector.Capture(store);
            Check(Scalar(db,"SELECT COUNT(*) FROM source_file WHERE kind='missing'")==1,"Repeated missing source wrote duplicate state");
            File.WriteAllText(rollout,meta + started + Usage("restored",10)+"\n");
            CodexCollector.Capture(store);
            Check(Text(db,"SELECT kind FROM source_file ORDER BY seq DESC LIMIT 1")=="replaced","Source restoration missing");
            Console.WriteLine("PASS: transactional cursor, failed attempt, truncation, replacement and missing-source recovery");

            // The changed record lies outside both of the former 4 KiB checkpoints.
            var padding = new string(' ', 8192) + "\n";
            var middle = meta + padding + Usage("middle-old", 10) + "\n" + padding;
            File.WriteAllText(rollout, middle);
            CodexCollector.Capture(store);
            File.WriteAllText(rollout, middle.Replace("middle-old", "middle-new", StringComparison.Ordinal) + Usage("after-middle", 10) + "\n");
            CodexCollector.Capture(store);
            Check(Scalar(db, "SELECT COUNT(*) FROM usage WHERE response_id IN ('middle-old','middle-new','after-middle')") == 3,
                "Rewrite in the middle followed by an append lost a response");
            Console.WriteLine("PASS: middle rewrite followed by append is replayed");

            using(var stop=new CancellationTokenSource())
            {
                var runsBeforeWatch = Scalar(db, "SELECT COUNT(*) FROM _runs");
                var watch=Task.Run(()=>CodexCollector.Watch(store,stop.Token));
                await Until(()=>Scalar(db,"SELECT COUNT(*) FROM _runs WHERE stopped_at IS NULL AND confirmed_until_at IS NOT NULL")==1);
                var runId = Scalar(db, "SELECT run FROM _runs WHERE stopped_at IS NULL");
                Execute(source,"UPDATE threads SET name='watched'");
                await Until(()=>Text(db,"SELECT name FROM thread WHERE name IS NOT NULL ORDER BY seq DESC LIMIT 1")=="watched");
                File.AppendAllText(rollout,Usage("watch",11)+"\n");
                await Until(()=>Scalar(db,"SELECT COUNT(*) FROM usage WHERE response_id='watch'")==1);
                var watchedMiddle = File.ReadAllText(rollout).Replace("middle-new", "middle-now", StringComparison.Ordinal);
                File.WriteAllText(rollout, watchedMiddle + Usage("watch-middle-append", 11) + "\n");
                await Until(()=>Scalar(db,"SELECT COUNT(*) FROM usage WHERE response_id='watch-middle-append'")==1);
                Check(Scalar(db, "SELECT COUNT(*) FROM usage WHERE response_id='middle-now'") == 0,
                    "Notification append replayed an unchecked middle rewrite before reconciliation");
                var beforeFailure=File.ReadAllBytes(rollout);
                var confirmed = Scalar(db, "SELECT confirmed_until_at FROM _runs WHERE stopped_at IS NULL");
                var failedBefore = Scalar(db, "SELECT COUNT(*) FROM _coverage WHERE evidence='read_failed'");
                File.AppendAllText(rollout,"{\"type\":\"token_usage_record\", invalid}\n");
                await Until(()=>Scalar(db,"SELECT COUNT(*) FROM _coverage WHERE evidence='read_failed'")>failedBefore);
                Check(Scalar(db, "SELECT confirmed_until_at FROM _runs WHERE stopped_at IS NULL") == confirmed,
                    "Failed round advanced run confirmation");
                Check(!watch.IsCompleted,"Malformed source terminated watcher");
                File.WriteAllBytes(rollout,beforeFailure.Concat(Encoding.UTF8.GetBytes(Usage("repaired",12)+"\n")).ToArray());
                await Until(()=>Scalar(db,"SELECT COUNT(*) FROM usage WHERE response_id='repaired'")==1);
                var beforeNonObject=File.ReadAllBytes(rollout);
                failedBefore=Scalar(db,"SELECT COUNT(*) FROM _coverage WHERE evidence='read_failed'");
                File.AppendAllText(rollout,"[\"token_usage_record\"]\n");
                await Until(()=>Scalar(db,"SELECT COUNT(*) FROM _coverage WHERE evidence='read_failed'")>failedBefore);
                await Task.WhenAny(watch,Task.Delay(150));
                Check(!watch.IsCompleted,"Non-object JSON terminated watcher");
                File.WriteAllBytes(rollout,beforeNonObject.Concat(Encoding.UTF8.GetBytes(Usage("repaired-object",13)+"\n")).ToArray());
                await Until(()=>Scalar(db,"SELECT COUNT(*) FROM usage WHERE response_id='repaired-object'")==1);
                await Task.Delay(400);
                var beforeRename=Scalar(db,"SELECT confirmed_until_at FROM _runs WHERE stopped_at IS NULL");
                var unrelated=Path.Combine(root,"unrelated.tmp");
                File.WriteAllText(unrelated,"unrelated");
                File.Move(unrelated,unrelated+".renamed");
                await Task.Delay(500);
                Check(Scalar(db,"SELECT confirmed_until_at FROM _runs WHERE stopped_at IS NULL")==beforeRename,"Unrelated rename triggered capture");
                Check(Scalar(db, "SELECT COUNT(*) FROM _runs") == runsBeforeWatch + 1, "Watch rounds opened extra runs");
                Check(Scalar(db, $"SELECT COUNT(*) FROM _coverage WHERE evidence='read_failed' AND run={runId}") >= 2, "Failures did not point to the watching run");
                Check(Scalar(db, $"SELECT COUNT(*) FROM usage WHERE run={runId} AND response_id IN ('watch','repaired','repaired-object')") == 3,
                    "Facts from separate rounds did not share the resident run");
                stop.Cancel();await watch.WaitAsync(TimeSpan.FromSeconds(5));
                Check(Text(db, $"SELECT stop_reason FROM _runs WHERE run={runId}") == "completed", "Cancellation did not close the run");
                CodexCollector.Capture(store);
                Check(Scalar(db, "SELECT COUNT(*) FROM usage WHERE response_id='middle-now'") == 1,
                    "Full reconciliation lost the middle rewrite after committing an append");
            }
            Console.WriteLine("PASS: database/rollout notifications, malformed source recovery, failure evidence and cancellation");

            using (var stop = new CancellationTokenSource())
            {
                var runs = Scalar(db, "SELECT COUNT(*) FROM _runs");
                var watch = Task.Run(() => CodexCollector.Watch(store, stop.Token, TimeSpan.FromSeconds(2)));
                try
                {
                    await Until(() => Scalar(db, "SELECT COUNT(*) FROM _runs") == runs + 1 &&
                        Scalar(db, "SELECT COUNT(*) FROM _runs WHERE stopped_at IS NULL AND confirmed_until_at IS NOT NULL") == 1);
                    var changed = File.ReadAllText(rollout).Replace("middle-now", "middle-due", StringComparison.Ordinal);
                    File.WriteAllText(rollout, changed + Usage("before-periodic", 14) + "\n");
                    await Until(() => Scalar(db, "SELECT COUNT(*) FROM usage WHERE response_id='before-periodic'") == 1);
                    Check(Scalar(db, "SELECT COUNT(*) FROM usage WHERE response_id='middle-due'") == 0,
                        "The append is committed before the next periodic reconciliation");
                    for (var i = 0; i < 15; i++)
                    {
                        File.AppendAllText(rollout, " \n");
                        await Task.Delay(200);
                    }
                    Check(Scalar(db, "SELECT COUNT(*) FROM usage WHERE response_id='middle-due'") == 1,
                        "Continuous notifications must not postpone periodic reconciliation");
                }
                finally { stop.Cancel(); await watch.WaitAsync(TimeSpan.FromSeconds(5)); }
            }
            Console.WriteLine("PASS: periodic full reconciliation replays a middle rewrite under continued append notifications");

            CheckStateSchema();

            void CheckStateSchema()
            {
                var pollCount = Scalar(db, "SELECT count(*) FROM thread WHERE via='poll'");
                Execute(source, "ALTER TABLE threads RENAME COLUMN is_pinned TO changed_pin");
                File.AppendAllText(rollout, Usage("state-schema-changed", 15) + "\n");
                CodexCollector.Capture(store);
                Check(Scalar(db, "SELECT COUNT(*) FROM usage WHERE response_id='state-schema-changed'") == 1,
                    "A changed state_5 schema blocked rollout facts");
                Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE scope='current_state' AND evidence='schema_broken' AND json_extract(detail,'$.path')='threads.is_pinned'") == 1,
                    "Missing threads.is_pinned did not persist schema_broken");
                Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE scope='current_state' AND evidence='unknown_field' AND json_extract(detail,'$.value')='changed_pin'") == 1,
                    "Renamed column lost its unknown_field diagnostic");
                Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE scope='current_state' AND evidence='read_failed'") == 0 &&
                    Scalar(db, "SELECT count(*) FROM thread WHERE via='poll'") == pollCount,
                    "Schema drift caused a read failure or invalidated known thread fields");
                Execute(source, "ALTER TABLE threads RENAME COLUMN changed_pin TO is_pinned; UPDATE threads SET is_pinned=1");
                CodexCollector.Capture(store);
                Check(Scalar(db, "SELECT pinned FROM thread WHERE key='t' AND pinned IS NOT NULL ORDER BY seq DESC LIMIT 1") == 1, "state_5 reads resume after schema repair");
                Console.WriteLine("PASS: state_5 schema failures leave scoped evidence and rollout facts keep committing");
            }

            var replacementHome=Path.Combine(root,"recreated-source");
            var replacementStore=Path.Combine(root,"replacement-store");
            void CreateSource(string title)
            {
                Directory.CreateDirectory(replacementHome);
                using var stateCopy=Open(Path.Combine(replacementHome,"state_5.sqlite"));
                source.BackupDatabase(stateCopy);
                Execute(stateCopy,"UPDATE threads SET name=$p0",title);
                var recreatedSessions = Directory.CreateDirectory(Path.Combine(replacementHome, "sessions"));
                File.Copy(rollout, Path.Combine(recreatedSessions.FullName, filename));
            }
            CreateSource("before-recreation");
            Environment.SetEnvironmentVariable("CODEX_HOME",replacementHome);
            using(var stop=new CancellationTokenSource())
            {
                var watch=Task.Run(()=>CodexCollector.Watch(replacementStore,stop.Token));
                try
                {
                    await Until(()=>TranscriptSegments.Latest(replacementStore, "codex") is not null);
                    using var replacementDb=Open(TranscriptSegments.Latest(replacementStore, "codex")!);
                    await Until(()=>Text(replacementDb,"SELECT name FROM thread WHERE name IS NOT NULL ORDER BY seq DESC LIMIT 1")=="before-recreation");
                    Directory.Move(replacementHome,replacementHome+".old");
                    CreateSource("after-recreation");
                    await Until(()=>Text(replacementDb,"SELECT name FROM thread WHERE name IS NOT NULL ORDER BY seq DESC LIMIT 1")=="after-recreation");
                    using var recreatedState=Open(Path.Combine(replacementHome,"state_5.sqlite"));
                    Execute(recreatedState,"UPDATE threads SET name='after-rebind'");
                    await Until(()=>Text(replacementDb,"SELECT name FROM thread WHERE name IS NOT NULL ORDER BY seq DESC LIMIT 1")=="after-rebind");
                }
                finally { stop.Cancel(); await watch.WaitAsync(TimeSpan.FromSeconds(5)); }
            }
            Console.WriteLine("PASS: recreated source directory restores database notifications");

            // Never observed poll fields stay absent.
            var stateless = Path.Combine(root, "stateless-source");
            var statelessStore = Path.Combine(root, "stateless-store");
            var statelessSessions = Directory.CreateDirectory(Path.Combine(stateless, "sessions")).FullName;
            File.Copy(rollout, Path.Combine(statelessSessions, filename));
            Environment.SetEnvironmentVariable("CODEX_HOME", stateless);
            using (var stop = new CancellationTokenSource())
            {
                var watch = Task.Run(() => CodexCollector.Watch(statelessStore, stop.Token));
                try
                {
                    await Until(() => TranscriptSegments.Latest(statelessStore, "codex") is not null);
                    using var statelessDb = Open(TranscriptSegments.Latest(statelessStore, "codex")!);
                    await Until(() => Scalar(statelessDb, "SELECT COUNT(*) FROM _progress WHERE scope LIKE 'cursor:%'") == 1);
                    File.Copy(rollout, Path.Combine(statelessSessions, "rollout-second-" + filename["rollout-".Length..]));
                    await Until(() => Scalar(statelessDb, "SELECT COUNT(*) FROM _progress WHERE scope LIKE 'cursor:%'") == 2);
                    // A third round's rollouts commit only after the second round has read current state.
                    File.Copy(rollout, Path.Combine(statelessSessions, "rollout-third-" + filename["rollout-".Length..]));
                    await Until(() => Scalar(statelessDb, "SELECT COUNT(*) FROM _progress WHERE scope LIKE 'cursor:%'") == 3);
                    Check(Scalar(statelessDb, "SELECT COUNT(*) FROM _coverage WHERE evidence='read_failed'") == 0, "a second round without state_5 reads current state again");
                }
                finally { stop.Cancel(); await watch.WaitAsync(TimeSpan.FromSeconds(5)); }
            }
            using (var check = Open(TranscriptSegments.Latest(statelessStore, "codex")!))
                Check(Scalar(check, "SELECT COUNT(*) FROM thread WHERE via='poll'") == 0, "Never known thread state generated unknown patches");
            using (var check = Open(TranscriptSegments.Latest(statelessStore, "codex")!))
            {
                Check(Scalar(check, "SELECT count(*) FROM usage WHERE response_id='before-periodic'") == 1,
                    "Multiple rollouts for one thread duplicated the response");
                var statePath = Path.Combine(stateless, "state_5.sqlite");
                using (var copied = Open(statePath)) source.BackupDatabase(copied);
                CodexCollector.Capture(statelessStore);
                File.Delete(statePath);
                CodexCollector.Capture(statelessStore);
                CodexCollector.Capture(statelessStore);
                Check(Scalar(check, "SELECT count(*) FROM thread WHERE unknown='archived,name,pinned'") == 1,
                    "Disappearing database must invalidate known fields once");
            }
            TranscriptSegments.Validate(statelessStore, "codex");
            TranscriptSegments.Validate(replacementStore, "codex");
            TranscriptSegments.Validate(store, "codex");

            var rolloverStore = Path.Combine(root, "rollover-store");
            var rolloverHome = Path.Combine(root, "rollover-home");
            var rolloverPath = Path.Combine(Directory.CreateDirectory(Path.Combine(rolloverHome, "sessions")).FullName, filename);
            const string laterTurn = """{"type":"turn_context","payload":{"turn_id":"other","model":"model-b"}}""";
            File.WriteAllText(rolloverPath, meta + context + "\n" + laterTurn + "\n");
            var clock = DateTimeOffset.Parse("2026-01-31T23:59:00Z");
            using (var writer = new SegmentStreamWriter(rolloverStore, CodexSchema.Schema, "test", clockUtcMs: () => clock.ToUnixTimeMilliseconds()))
            {
                CodexCollector.Capture(writer, rolloverHome, true);
                var firstPath = writer.CurrentPath;
                clock = clock.AddDays(1);
                File.AppendAllText(rolloverPath, Usage("across-month", 1) + "\n" + """
                    {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"UserMessage","content":[{"type":"text","text":"hello"},{"type":"local_image","path":"a.png"},{"type":"image","url":"data:image/png;base64,QUJD"},{"type":"image","url":"https://example.test/signed"},{"type":"document","file_id":"file_1"},{"type":"document","ref":"data:application/pdf;base64,QUJD"},{"type":"future_block","secret":"hidden"}]}}}
                    {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"AgentMessage","content":[{"type":"Text","text":"world"},{"type":"text","text":"!"}]}}}
                    {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"CommandExecution","exit_code":0}}}
                    """ + "\n");
                CodexCollector.Capture(writer, rolloverHome, true);
                Check(writer.CurrentPath != firstPath, "Month boundary did not roll the segment");
                using var next = Open(writer.CurrentPath);
                Check(Text(next, "SELECT model FROM usage WHERE response_id='across-month'") == "model-a", "Rollover lost turn model");
                Check(Text(next, "SELECT content FROM item WHERE item_type='UserMessage'") ==
                    """{"parts":[{"type":"text","text":"hello"},{"type":"image","ref":"a.png"},{"type":"image"},{"type":"image"},{"type":"document","ref":"file_1"},{"type":"document"}]}""",
                    "Local references survive and inline images and links stay in the raw record");
                Check(Text(next, "SELECT content FROM item WHERE item_type='AgentMessage'") ==
                    """{"parts":[{"type":"text","text":"world"},{"type":"text","text":"!"}]}""", "Agent text blocks stay ordered");
                Check(Scalar(next, """
                    SELECT count(*) FROM _coverage WHERE evidence='unknown_variant'
                        AND json_extract(detail,'$.fp')='codex:variant:item.content.type=future_block' AND detail NOT LIKE '%hidden%'
                    """) == 1, "Unknown Codex block records drift without its values");
                foreach (var type in new[] { "UserMessage", "AgentMessage" })
                {
                    var raw = TranscriptSegments.Raw(next, $"SELECT raw_zstd FROM item WHERE item_type='{type}'");
                    Check(File.ReadLines(rolloverPath).Contains(raw), "Raw dialogue differs from source line");
                }
                Check(Scalar(next, "SELECT count(*) FROM item WHERE item_type='CommandExecution' AND raw_zstd IS NULL") == 1, "Command has raw dialogue");
            }
            // Replacing a rollout can reattribute identical usage and item lines to a different thread.
            const string sharedUsage = """{"type":"token_usage_record","payload":{"response_id":"same-id","usage":{"total_tokens":3}}}""";
            const string sharedItem = """{"type":"event_msg","payload":{"type":"item_completed","item":{"type":"AgentMessage","content":"identical"}}}""";
            Environment.SetEnvironmentVariable("CODEX_HOME", rolloverHome);
            File.AppendAllText(rolloverPath, sharedUsage + "\n" + sharedItem + "\n");
            CodexCollector.Capture(rolloverStore);
            File.WriteAllText(rolloverPath, """{"type":"session_meta","payload":{"id":"replacement-thread"}}""" + "\n" + sharedUsage + "\n" + sharedItem + "\n");
            CodexCollector.Capture(rolloverStore);
            using (var check = Open(TranscriptSegments.Latest(rolloverStore, "codex")!))
            {
                Check(Scalar(check, "SELECT count(DISTINCT thread) FROM usage WHERE response_id='same-id'") == 2,
                    "Response deduplication must use the owning thread even for identical JSONL");
                Check(Scalar(check, "SELECT count(DISTINCT thread) FROM item WHERE json_extract(content,'$.parts[0].text')='identical'") == 2,
                    "Item deduplication must use the owning thread even for identical JSONL");
            }

            // Truncated rollout without session_meta continues via payload.thread_id; completion-only turn keeps started_at;
            // mid-file model rewrite updates usage.model; broken rollout does not block state_5 polling; coexisting .jsonl+.jsonl.zst captures tail.
            var edgeHome = Path.Combine(root, "edge-home");
            var edgeStore = Path.Combine(root, "edge-store");
            var edgeSessions = Directory.CreateDirectory(Path.Combine(edgeHome, "sessions")).FullName;
            var edgeRollout = Path.Combine(edgeSessions, filename);
            using (var edgeState = Open(Path.Combine(edgeHome, "state_5.sqlite")))
                Execute(edgeState, "CREATE TABLE threads(id TEXT PRIMARY KEY,name TEXT,archived INT,is_pinned INT); INSERT INTO threads VALUES('t','initial',0,0);");
            Environment.SetEnvironmentVariable("CODEX_HOME", edgeHome);
            const string ctxA = """{"type":"turn_context","payload":{"thread_id":"t","turn_id":"turn1","model":"model-a"}}""";
            const string usage1 = """{"type":"token_usage_record","payload":{"thread_id":"t","turn_id":"turn1","response_id":"r-model","usage":{"input_tokens":5,"output_tokens":5}}}""";
            File.WriteAllText(edgeRollout, meta + ctxA + "\n" + usage1 + "\n");
            CodexCollector.Capture(edgeStore);
            // Mid-file model rewrite caught on full reconcile updates usage.model.
            File.WriteAllText(edgeRollout, meta + ctxA.Replace("model-a", "model-b", StringComparison.Ordinal) + "\n" + usage1 + "\n");
            CodexCollector.Capture(edgeStore);
            // Truncate away session_meta and keep writing with payload.thread_id + completion-only turn with started_at.
            const string doneOnly = """{"type":"event_msg","payload":{"type":"task_complete","thread_id":"t","turn_id":"done-only","started_at":1767225600,"completed_at":1767225660}}""";
            File.WriteAllText(edgeRollout, doneOnly + "\n");
            CodexCollector.Capture(edgeStore);
            // Coexisting .jsonl.zst with extra tail record.
            var zstPath = edgeRollout + ".zst";
            var tailBytes = Encoding.UTF8.GetBytes(doneOnly + "\n" + """{"type":"token_usage_record","payload":{"thread_id":"t","turn_id":"turn1","response_id":"zst-coexist","usage":{"input_tokens":1,"output_tokens":1}}}""");
            using (var comp = new Compressor()) File.WriteAllBytes(zstPath, comp.Wrap(tailBytes).ToArray());
            CodexCollector.Capture(edgeStore);
            File.Delete(zstPath);
            // Broken rollout must not block state_5 polling.
            using (var edgeState = Open(Path.Combine(edgeHome, "state_5.sqlite")))
                Execute(edgeState, "UPDATE threads SET name='updated-while-broken'");
            File.AppendAllText(edgeRollout, "{not-valid-json\n");
            try { CodexCollector.Capture(edgeStore); throw new Exception("Expected broken rollout"); } catch (InvalidDataException) { }
            using (var check = Open(TranscriptSegments.Latest(edgeStore, "codex")!))
            {
                Check(Text(check, "SELECT model FROM usage WHERE response_id='r-model' ORDER BY seq DESC LIMIT 1") == "model-b",
                    "Full reconcile updates usage model after mid-file turn_context rewrite");
                Check(Scalar(check, "SELECT count(*) FROM turn WHERE key='t/done-only' AND status='completed' AND started_at=1767225600000 AND ended_at=1767225660000") == 1,
                    "Truncated rollout without session_meta keeps payload.thread_id and completion-only turn started_at");
                Check(Scalar(check, "SELECT count(*) FROM usage WHERE response_id='zst-coexist'") == 1,
                    "Coexisting .jsonl.zst tail record is captured");
                Check(Text(check, "SELECT name FROM thread WHERE key='t' AND name IS NOT NULL ORDER BY seq DESC LIMIT 1") == "updated-while-broken",
                    "Broken rollout does not block state_5 polling");
            }
            TranscriptSegments.Validate(edgeStore, "codex");
            TranscriptSegments.Validate(rolloverStore, "codex");
            Console.WriteLine("PASS: missing state, rollover attribution, edge isolation and raw dialogue");

        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", previousHome);
            DirectoryPaths.DeleteTreeWithSegments(new DirectoryInfo(root));
        }
    }

    static void CheckRealtime(string root)
    {
        var home = Path.Combine(root, "realtime-home");
        var store = Path.Combine(root, "realtime-store");
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "sessions")).FullName, "rollout-voice.jsonl");
        const string rows = """
            {"type":"session_meta","payload":{"id":"t"}}
            {"type":"turn_context","payload":{"turn_id":"before"}}
            {"timestamp":"2026-01-01T00:00:00Z","ordinal":270,"type":"realtime_item","payload":{"id":"a","realtime_session_id":"s","type":"realtime_session_started"}}
            {"timestamp":"2026-01-01T00:00:01Z","ordinal":271,"type":"realtime_item","payload":{"id":"b","realtime_session_id":"s","type":"transcript_segment","role":"user","text":"hello"}}
            {"timestamp":"2026-01-01T00:00:02Z","ordinal":276,"type":"realtime_item","payload":{"id":"c","realtime_session_id":"s","type":"transcript_segment","role":"assistant","text":"hi"}}
            {"timestamp":"2026-01-01T00:00:03Z","ordinal":277,"type":"realtime_item","payload":{"id":"d","realtime_session_id":"s","type":"realtime_session_closed","outcome":"ended"}}
            {"type":"turn_context","payload":{"turn_id":"after"}}
            """ + "\n";
        using var writer = new SegmentStreamWriter(store, CodexSchema.Schema, "v1");
        File.WriteAllText(path, rows);
        CodexCollector.Capture(writer, home, true);
        using var db = Open(writer.CurrentPath);
        Check(Scalar(db, "SELECT count(*) FROM item WHERE kind='realtime_item'") == 4, "Missing realtime items");
        Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE mode='drift'") == 0, "Unexpected realtime drift");
        (string Id, string Type, string Content)[] expected = [
            ("a", "realtime_session_started", """{"realtime_session_id":"s"}"""),
            ("b", "transcript_segment", """{"realtime_session_id":"s","role":"user","text":"hello"}"""),
            ("c", "transcript_segment", """{"realtime_session_id":"s","role":"assistant","text":"hi"}"""),
            ("d", "realtime_session_closed", """{"realtime_session_id":"s","outcome":"ended"}"""),
        ];
        var lines = File.ReadAllLines(path);
        for (var i = 0; i < expected.Length; i++)
        {
            var (id, type, content) = expected[i];
            var where = $"FROM item WHERE kind='realtime_item' AND item_id='{id}'";
            Check(Scalar(db, $"""
                SELECT count(*) {where} AND item_type='{type}' AND thread='t' AND turn_id IS NULL
                AND recorded_at={1767225600000 + i * 1000} AND started_at IS NULL AND completed_at IS NULL
                AND content='{content}'
                """) == 1, "Unexpected realtime fields for " + id);
            if (type == "transcript_segment")
                Check(TranscriptSegments.Raw(db, $"SELECT raw_zstd {where}") == lines[i + 2], "Transcript differs from source line");
            else Check(Scalar(db, $"SELECT count(*) {where} AND raw_zstd IS NULL") == 1, "Session boundary has raw dialogue");
        }
        File.WriteAllText(path, "\n" + rows);
        CodexCollector.Capture(writer, home, true);
        Check(Scalar(db, "SELECT count(*) FROM item WHERE kind='realtime_item'") == 4, "Replay duplicated realtime items");
        File.AppendAllText(path, """
            {"type":"realtime_item","payload":{"type":"future_item","id":"e","realtime_session_id":"s"}}
            {"type":"realtime_item","payload":{"type":"transcript_segment","id":"f","realtime_session_id":"s","role":"guest","text":"hello","extra":true}}
            """ + "\n");
        CodexCollector.Capture(writer, home, true);
        Check(Text(db, "SELECT item_id FROM item ORDER BY seq DESC LIMIT 1") == "f" &&
            Scalar(db, "SELECT count(*) FROM item WHERE item_id='e'") == 0, "Only known realtime subtypes should be captured");
        Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE mode='drift'") == 3, "Duplicate or missing realtime drift");
        foreach (var fp in new[] { "variant:realtime_item.payload.type=future_item", "variant:realtime_item.transcript_segment.role=guest",
            "field:realtime_item.payload.type=transcript_segment.extra" })
            Check(Scalar(db, $"SELECT count(*) FROM _coverage WHERE json_extract(detail,'$.fp')='codex:{fp}'") == 1, "Missing " + fp);
        Console.WriteLine("PASS: realtime sessions, transcript replay, raw dialogue and drift");
    }

    static void CheckChatGpt(string root)
    {
        var store = Path.Combine(root, "chatgpt-store");
        var home = Directory.CreateDirectory(Path.Combine(root, "chatgpt-home")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(home, "Cache", "Cache_Data")).FullName;
        const string thread = "01111111-2222-3333-4444-555555555555";
        using var catalog = Open(Path.Combine(Directory.CreateDirectory(Path.Combine(home, "sqlite")).FullName, "codex.db"));
        Execute(catalog, $"""
            CREATE TABLE local_thread_catalog(thread_id TEXT,display_title TEXT,source_created_at REAL,source_updated_at REAL,source_kind TEXT,conversation_origin TEXT);
            INSERT INTO local_thread_catalog VALUES('{thread}','Current',100,300,'chatgpt',NULL),('other','Not ChatGPT',100,200,'vscode',NULL);
            """);
        var key = "https://chatgpt.com/backend-api/conversations/" + thread;
        void Cache(string file, string url, string body, int status = 200)
        {
            using var stream = File.Create(Path.Combine(cache, file + "_0"));
            using var w = new BinaryWriter(stream);
            var bytes = Encoding.UTF8.GetBytes("1/0/_dk_https://chatgpt.com https://chatgpt.com " + url);
            w.Write(0xfcfb6d1ba7725c30UL); w.Write(5); w.Write(bytes.Length); w.Write(0L); w.Write(bytes);
            using (var compressed = new System.IO.Compression.BrotliStream(stream, System.IO.Compression.CompressionLevel.Fastest, true))
                compressed.Write(Encoding.UTF8.GetBytes(body));
            void End(int length) { w.Write(0xf4fa6f45970d41d8UL); w.Write(0L); w.Write(length); w.Write(0); }
            End(0);
            var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Cached\0content-encoding:br\0");
            w.Write(headers); End(headers.Length);
        }
        void Scan()
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", home);
            try { CodexCollector.Capture(store); }
            finally { Environment.SetEnvironmentVariable("CODEX_HOME", root); }
        }
        const string prompt = """
            {"id":"u","create_time":123.125,"author":{"role":"user"},"recipient":"all","metadata":{"private_field":"secret"},
             "content":{"content_type":"multimodal_text","parts":["one",{"content_type":"image_asset_pointer","asset_pointer":"file-service://pic","url":"secret"},{"content_type":"audio_transcription","text":"two"}]}}
            """;
        const string answer = """
            {"id":"a","create_time":124,"author":{"role":"assistant"},"recipient":"all","channel":"final","metadata":{"automation_id":"job"},"content":{"content_type":"text","parts":["reply"]}}
            """;
        Cache("map", key, $$"""
            {"conversation_id":"{{thread}}","title":"Older","update_time":200,"current_node":"a","mapping":{
              "u":{"parent":null,"message":{{prompt}}},
              "h":{"parent":"u","message":{"id":"h","author":{"role":"assistant"},"recipient":"all","content":{"content_type":"thoughts","parts":["secret"]} } },
              "b":{"parent":"u","message":{{answer.Replace("\"a\"", "\"b\"")}}},
              "a":{"parent":"h","message":{{answer}} } } }
            """);
        Cache("page", key + "?limit=1", $$"""
            {"conversation_id":"{{thread}}","update_time":201,"current_node":"a","page_info":{"has_previous_page":true,"has_next_page":false},"messages":[{{answer}}]}
            """);
        Cache("list", "https://chatgpt.com/backend-api/conversations?limit=1", """
            {"items":[{"id":"01111111-2222-3333-4444-666666666666","title":"List only","update_time":"2026-12-26T00:00:00Z"}]}
            """);
        Cache("failed", key+"?failed", """{"detail":"access denied"}""", 403);
        const string temporary = "01111111-2222-3333-4444-777777777777";
        Cache("temporary", key.Replace(thread, temporary), $$"""
            {"conversation_id":"{{temporary}}","is_temporary_chat":true,"messages":[{{prompt}}]}
            """);
        Cache("foreign", key.Replace("chatgpt.com","example.org"), $$"""{"conversation_id":"{{thread}}","title":"secret","update_time":400,"messages":[]}""");
        Scan();
        using var db = Open(TranscriptSegments.Latest(store, "chatgpt") ?? throw new Exception("No ChatGPT stream"));
        Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE mode='drift'")==0, "Non-success HTTP response caused drift");
        Check(Scalar(db, $"SELECT count(*) FROM conversation WHERE key='{temporary}'")==0, "Temporary chat was stored");
        var count = Scalar(db, "SELECT count(*) FROM message");
        var conversations = Scalar(db, "SELECT count(*) FROM conversation");
        Scan();
        Check(Scalar(db, "SELECT count(DISTINCT key) FROM conversation")==2 && Scalar(db,"SELECT count(*) FROM conversation")==conversations &&
            Text(db, $"SELECT title FROM conversation WHERE key='{thread}' AND title IS NOT NULL ORDER BY seq DESC LIMIT 1")=="Current", "Catalog conflict or list lost");
        Check(count==3 && Scalar(db,"SELECT count(*) FROM message")==count &&
            Text(db,"SELECT previous_message FROM message WHERE key LIKE '%/a' AND previous_message IS NOT NULL")=="u", "Branch, pagination or deduplication");
        Check(Scalar(db, "SELECT created_at FROM message WHERE key LIKE '%/u'")==123125 &&
            Text(db, "SELECT json_extract(content,'$.parts[2].text') FROM message WHERE key LIKE '%/u'")=="two" &&
            !TranscriptSegments.Raw(db, "SELECT raw_zstd FROM message WHERE key LIKE '%/u'").Contains("secret"), "Multimodal timestamp, order or redaction");
        Cache("broken", key+"?broken", "not JSON");
        Cache("page", key+"?limit=1", $$"""
            {"conversation_id":"{{thread}}","update_time":401,"current_node":"a","messages":[{{answer.Replace("reply","revised answer")}}]}
            """);
        File.Delete(Path.Combine(cache,"map_0"));
        Scan();
        Check(Scalar(db, "SELECT count(*) FROM message")==count+1 && Scalar(db, "SELECT count(*) FROM message WHERE op='gone'")==0 &&
            Text(db,"SELECT json_extract(content,'$.parts[0].text') FROM message ORDER BY seq DESC LIMIT 1")=="revised answer", "Lost revision or treated eviction as deletion");
        Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE scope='cache' AND evidence='read_failed'")==1,
            "Corrupt response did not report a scoped read failure");
        Cache("broken", key+"?broken", $$"""
            {"conversation_id":"{{thread}}","update_time":402,"current_node":"next","messages":[
              {"id":"hidden","author":{"role":"user"},"recipient":"all","metadata":{"is_visually_hidden_from_conversation":true},"content":{"content_type":"text","parts":["secret"]} },
              {"id":"tool","author":{"role":"assistant"},"channel":"commentary","recipient":"functions","content":{"content_type":"text","parts":["secret"]} },
              {"id":"next","author":{"role":"user"},"create_time":402,"recipient":"all","metadata":{"parent_id":"a","attachments":[{"id":"doc","mime_type":"application/pdf","url":"secret"}]},
               "content":{"content_type":"multimodal_text","parts":["next",{"content_type":"image_asset_pointer","asset_pointer":"https://example.test/?sig=secret"}]} }]}
            """);
        Scan();
        Check(Scalar(db, "SELECT count(DISTINCT key) FROM message")==4 &&
            Text(db, "SELECT previous_message FROM message WHERE key LIKE '%/next'")=="a" &&
            Text(db, "SELECT json_extract(content,'$.parts[2].ref') FROM message WHERE key LIKE '%/next'")=="doc" &&
            !TranscriptSegments.Raw(db, "SELECT raw_zstd FROM message WHERE key LIKE '%/next'").Contains("secret"),
            "Recovery after cache failure, adjacent page, hidden messages or media privacy");
        const string partial = "01111111-2222-3333-4444-666666666666";
        var partialKey = key.Replace(thread, partial);
        Cache("middle", partialKey, $$"""
            {"conversation_id":"{{partial}}","update_time":300,"current_node":"next","page_info":{"has_next_page":true},"messages":[{{answer}}]}
            """);
        Scan();
        Check(Text(db, $"SELECT current_message FROM conversation WHERE key='{partial}' AND current_message IS NOT NULL")=="a",
            "No messages readable when only a partial page is cached");
        Cache("end", partialKey, $$"""
            {"conversation_id":"{{partial}}","update_time":310,"current_node":"a","messages":[{{answer}}]}
            """);
        Scan();
        db.Close();
        using (var rollover = new SegmentStreamWriter(store, ChatGptSchema.Schema, "fixture",
            clockUtcMs: () => DateTimeOffset.UtcNow.AddMonths(1).ToUnixTimeMilliseconds()))
            rollover.Stop();
        Check(TranscriptSegments.Paths(store, "chatgpt").Count() > 1, "ChatGPT rollover fixture");
        Cache("stale", key + "?older", $$"""
            {"conversation_id":"{{thread}}","update_time":190,"current_node":"a","messages":[{{prompt}},{{answer}}]}
            """);
        Scan();
        using var after = Open(TranscriptSegments.Latest(store, "chatgpt")!);
        Check(Scalar(after, "SELECT count(*) FROM message WHERE content IS NOT NULL")==0,
            "Reappearing stale page overwrote a newer answer across rollover");
        Cache("previous", partialKey+"?older", $$"""
            {"conversation_id":"{{partial}}","update_time":200,"current_node":"a","messages":[{{prompt}},{{answer}}]}
            """);
        Scan();
        Check(Text(after, $"SELECT previous_message FROM message WHERE key='{partial}/a'")=="u" &&
            Scalar(after, $"SELECT count(content) FROM message WHERE key='{partial}/a'")==0,
            "An older page must restore missing links after rollover without replacing a known body");
        TranscriptSegments.Validate(store,"chatgpt");
        Console.WriteLine("PASS: ChatGPT catalog, cache, branches, partial pages, revisions, redaction and eviction");
    }

    static void CheckDrift(string root)
    {
        var home = Path.Combine(root, "drift-home");
        var store = Path.Combine(root, "drift-store");
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "sessions")).FullName, "rollout-drift.jsonl");
        const string unknown = """{"type":"new_event","payload":{"text":"private-body"}}""" + "\n";
        File.WriteAllText(path, unknown + unknown + """
            {"type":"world_state","payload":{}}
            {"type":"event_msg","payload":{"type":"token_count"}}
            {"type":"response_item","payload":{"type":"message"}}
            """ + "\n");
        using (var writer = new SegmentStreamWriter(store, CodexSchema.Schema, "v1"))
        {
            CodexCollector.Capture(writer, home, true);
            using var db = Open(writer.CurrentPath);
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE evidence='unknown_variant'") == 1, "Missing or repeated new rollout type");
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE evidence='schema_broken'") == 0, "Ignored and unknown records require no thread");
            File.AppendAllText(path, unknown + """{"type":"event_msg","payload":{"type":"task_started","turn_id":"t"}}""" + "\n");
            CodexCollector.Capture(writer, home, true);
            Check(Text(db, "SELECT json_extract(detail,'$.shape.payload') FROM _coverage WHERE evidence='schema_broken' AND json_extract(detail,'$.path')='thread_id'") == "obj",
                "Missing thread reports only the envelope shape");
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE mode='drift'") == 2, "Same version re-reported drift");
        }
        using (var writer = new SegmentStreamWriter(store, CodexSchema.Schema, "v2"))
        {
            File.AppendAllText(path, unknown + """
                {"type":"session_meta","outer":0,"payload":{"id":"t","cwd":"/private-work","new_field":"private-body"}}
                {"type":"event_msg","payload":{"type":"turn_aborted","turn_id":null}}
                {"type":"event_msg","payload":{"type":"task_started"}}
                {"type":"event_msg","payload":{"type":"task_complete","turn_id":123}}
                {"type":"turn_context","payload":{"turn_id":""}}
                {"type":"token_usage_record","payload":{"response_id":"r","usage":null}}
                {"type":"event_msg","payload":{"type":null}}
                {"type":"event_msg","payload":{"type":"new_message"}}
                {"type":"response_item","payload":{"type":"new_response"}}
                {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"NewItem"}}}
                {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"Extension","kind":"new_extension"}}}
                {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"FileChange","new_change":true,"changes":{"/private-work/secret":{"type":"add"}}}}}
                {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"Extension","kind":"clock.sleep","durationMs":100}}}
                {"type":"token_usage_record","payload":{"usage":{"total_tokens":3}}}
                """ + "\n");
            var state = Path.Combine(home, "state_5.sqlite");
            using (var source = Open(state))
                Execute(source, "CREATE TABLE threads(id TEXT, name TEXT, archived INT, is_pinned INT, new_column TEXT)");
            CodexCollector.Capture(writer, home, true);
            using var db = Open(writer.CurrentPath);
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE json_extract(detail, '$.fp')='codex:variant:type=new_event'") == 2,
                "New version did not re-report the same variant");
            foreach (var value in new[] { "new_message", "new_response", "NewItem", "new_extension" })
                Check(Scalar(db, $"SELECT count(*) FROM _coverage WHERE evidence='unknown_variant' AND json_extract(detail,'$.value')='{value}'") == 1,
                    "Missing or repeated variant " + value);
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE evidence='unknown_field'") == 4, "Only undeclared keys signal drift");
            foreach (var field in new[] { "outer", "new_field", "new_change", "new_column" })
                Check(Scalar(db, $"SELECT count(*) FROM _coverage WHERE evidence='unknown_field' AND json_extract(detail,'$.value')='{field}'") == 1,
                    "Missing or repeated field " + field);
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE evidence='schema_broken' AND json_extract(detail,'$.path')='token_usage_record.response_id'") == 1,
                "Usage without response ID was silent");
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE json_extract(detail,'$.fp')='codex:broken:turn_aborted.turn_id'") == 0,
                "An explicit null turn ID was reported as drift");
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE json_extract(detail,'$.fp')='codex:broken:turn_started.turn_id'") == 1,
                "A missing turn ID was silent");
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE json_extract(detail,'$.path') IN ('turn_completed.turn_id','turn_context.turn_id')") == 2,
                "Numeric and empty turn IDs were silent");
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE json_extract(detail,'$.path') IN ('token_usage_record.usage','event_msg.payload.type') AND evidence='schema_broken'") == 0,
                "Null usage or discriminator was reported as broken");
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE detail LIKE '%private-%' OR detail LIKE '%drift-home%'") == 0,
                "Drift detail contains business content or filesystem paths");
            Check(Text(db, "SELECT json_extract(detail,'$.at') FROM _coverage ORDER BY seq LIMIT 1") == "rollout-drift:1", "Rollout locator");
            File.Move(state, Path.Combine(home, "state_6.sqlite"));
            CodexCollector.Capture(writer, home, true);
            Check(Scalar(db, "SELECT count(*) FROM _coverage WHERE scope='current_state' AND evidence='schema_broken' AND json_extract(detail,'$.fp')='codex:broken:state_db'") == 1,
                "Replaced database was silent");
        }
        TranscriptSegments.Validate(store, "codex");
        Console.WriteLine("PASS: Codex drift, version deduplication, redaction and state database replacement");
    }

    static string Usage(string response, int output) => new JsonObject
    {
        ["type"] = "token_usage_record", ["timestamp"] = "2026-01-01T00:00:00Z",
        ["payload"] = new JsonObject
        {
            ["thread_id"] = "t", ["turn_id"] = "turn", ["response_id"] = response,
            ["usage"] = new JsonObject { ["input_tokens"] = 10, ["output_tokens"] = output }
        }
    }.ToJsonString();

    static SqliteConnection Open(string file)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=file,Pooling=false}.ToString());
        connection.Open(); return connection;
    }
    static void Execute(SqliteConnection db, string sql, params object?[] parameters)
    {
        using var command = db.CreateCommand(); command.CommandText=sql;
        for(var i=0;i<parameters.Length;i++)command.Parameters.AddWithValue($"$p{i}",parameters[i]??DBNull.Value);
        command.ExecuteNonQuery();
    }
    static long Scalar(SqliteConnection db,string sql)
    {
        using var command=db.CreateCommand();command.CommandText=sql;return Convert.ToInt64(command.ExecuteScalar());
    }

    static string? Text(SqliteConnection db,string sql){using var c=db.CreateCommand();c.CommandText=sql;return c.ExecuteScalar() as string;}
    static async Task Until(Func<bool> condition){using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));while(!condition())await Task.Delay(50,timeout.Token);}
}
