using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Collectors.Antigravity;
using Orisumi.Core;

internal static class AntigravityIncrementalChecks
{
    internal static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("orisumi-antigravity-");
        var home = Path.Combine(root.FullName, "source");
        var store = Path.Combine(root.FullName, "store");
        var oldHome = Environment.GetEnvironmentVariable("ANTIGRAVITY_HOME");
        Environment.SetEnvironmentVariable("ANTIGRAVITY_HOME", home);
        try
        {
            void Capture() => AntigravityCollector.Capture(store);
            Capture();
            using var db = Open(TranscriptSegments.Latest(store, "antigravity")!);
            Check("SELECT count(*) FROM _coverage", 0L);
            Check("SELECT count(*) FROM channel WHERE name='summaries'", 0L);
            Check("SELECT count(*) FROM _progress WHERE scope='summaries:state'", 0L);
            var dir = Directory.CreateDirectory(Path.Combine(home, "brain", "conv", ".system_generated", "logs"));
            var log = Path.Combine(dir.FullName, "transcript_full.jsonl");
            var summaryPath = Path.Combine(home, "conversation_summaries.db");
            using (var source = Open(summaryPath))
            {
                Sql(source, """
                    CREATE TABLE conversation_summaries(conversation_id TEXT PRIMARY KEY, parent_conversation_id TEXT, title TEXT,
                        preview TEXT, workspace_uris TEXT, agent_name TEXT, nesting_depth INTEGER, status TEXT, step_count INTEGER,
                        last_modified_time TEXT, last_user_input_time TEXT, killed);
                    INSERT INTO conversation_summaries VALUES('conv',NULL,'A','Preview','["file:///work"]',NULL,0,'RUNNING',1,
                        '2026-01-01T00:00:00Z','0001-01-01 00:00:00+00:00','false');
                    """);
                Capture();
                Check("SELECT count(*) FROM conversation WHERE key='conv' AND title='A' AND parent_conversation='' AND agent_name='' AND last_modified_at=1767225600000 AND last_user_input_at IS NULL AND killed=0", 1L);
                Capture();
                Check("SELECT count(*) FROM conversation", 1L);
                Sql(source, "UPDATE conversation_summaries SET title='B',status='DONE'");
                Capture();
                Check("SELECT count(*) FROM conversation WHERE title='B' AND status='DONE' AND preview IS NULL AND killed IS NULL AND unknown IS NULL", 1L);
                foreach (var (input, expected) in new[] { ("1", 1), ("0.0", 0), ("'true'", 1) })
                {
                    Sql(source, $"UPDATE conversation_summaries SET killed={input}");
                    Capture();
                    Check("SELECT killed FROM conversation ORDER BY seq DESC LIMIT 1", (long)expected);
                }
            }
            const string user = """{"step_index":0,"type":"USER_INPUT","source":"user","status":"DONE","content":"问题","thinking":"private","created_at":"2025-12-31T23:59:00Z"}""";
            const string planner = """{"step_index":1,"type":"PLANNER_RESPONSE","source":"model","status":"DONE","model":"test","created_at":"2026-01-01T00:02:00Z","input_tokens":10,"cache_read_tokens":2,"output_tokens":3,"content":"回答","tool_calls":[{"name":"read","args":{"x":1}}],"nested":{"signature":"secret","blocks":[{"type":"thinking","data":"hidden"}]}}""";
            const string generic = """{"step_index":2,"type":"FUTURE_STEP","status":"RUNNING","content":"omitted","created_at":"0001-01-01 00:00:00+00:00"}""";
            const string error = """{"step_index":3,"type":"ERROR_MESSAGE","content":"failure","error":{ "code": 7 }}""";
            const string checkpoint = """{"step_index":4,"type":"CHECKPOINT","content":"saved"}""";
            const string system = """{"step_index":5,"type":"SYSTEM_MESSAGE","content":"omitted"}""";
            File.WriteAllText(log, user + "\n" + planner);
            Capture();
            Check("SELECT count(*) FROM step", 1L);
            File.AppendAllText(log, "\n" + string.Join('\n', generic, error, checkpoint, system) + "\n");
            Capture();
            Check("SELECT count(*) FROM step", 6L);
            Check("SELECT count(*) FROM _coverage WHERE evidence='unknown_variant' AND json_extract(detail,'$.value')='FUTURE_STEP'", 1L);
            Check("SELECT count(*) FROM _coverage WHERE evidence='unknown_field' AND json_extract(detail,'$.value')='nested'", 1L);
            Check("SELECT count(*) FROM step WHERE step_type IN ('USER_INPUT','PLANNER_RESPONSE') AND content IS NOT NULL AND raw_zstd IS NOT NULL", 2L);
            Check("SELECT count(*) FROM step WHERE step_type IN ('FUTURE_STEP','SYSTEM_MESSAGE') AND content IS NULL AND created_at IS NULL AND raw_zstd IS NULL", 2L);
            Check("SELECT count(*) FROM step WHERE key='conv/1' AND model='test' AND input_tokens=12 AND cache_read_tokens=2 AND output_tokens=3 AND tool_calls_json='[{\"name\":\"read\"}]'", 1L);
            Check("SELECT count(*) FROM step WHERE key='conv/3' AND content='failure' AND error='{\"code\":7}' AND raw_zstd IS NULL", 1L);
            Check("SELECT count(*) FROM step WHERE key='conv/4' AND content='saved' AND raw_zstd IS NULL", 1L);
            foreach (var (index, content) in new[] { (0, "问题"), (1, "回答") })
            {
                var raw = TranscriptSegments.Raw(db, $"SELECT raw_zstd FROM step WHERE step_index={index}");
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.GetProperty("content").GetString() != content || raw.Contains("thinking") || raw.Contains("signature") || raw.Contains("hidden"))
                    throw new Exception("Dialogue content or redaction incorrect");
            }
            Check("SELECT event_time_min FROM _segment", 1767225540000L);
            Check("SELECT event_time_max=(SELECT max(end_at) FROM _coverage) FROM _segment", 1L);
            Check("SELECT max(created_at) FROM step", 1767225720000L);
            // An incremental status patch can omit source, type and token counts.
            File.AppendAllText(log, """{"step_index":1,"status":"ARCHIVED"}""" + "\n");
            Capture();
            Check("SELECT count(*) FROM step WHERE key='conv/1' AND status='ARCHIVED' AND step_type IS NULL AND model IS NULL AND unknown IS NULL", 1L);
            var updated = generic.Replace("RUNNING", "DONE", StringComparison.Ordinal);
            File.AppendAllText(log, updated + "\n");
            Capture();
            Check("SELECT count(*) FROM step WHERE key='conv/2' AND status='DONE' AND step_type IS NULL AND conversation IS NULL AND step_index IS NULL AND unknown IS NULL", 1L);
            using (var source = Open(summaryPath)) Sql(source, "ALTER TABLE conversation_summaries ADD COLUMN extra TEXT DEFAULT 'SECRET'");
            const string revision = """{"step_index":4,"metadata":{"SECRET-id":{"/SECRET/path":true}}}""";
            File.AppendAllText(log, """{"type":"USER_INPUT","content":"SECRET"}""" + "\n" + revision + "\n");
            Capture();
            Capture();
            Check("SELECT count(*) FROM _coverage WHERE evidence='unknown_variant'", 1L);
            Check("SELECT count(*) FROM _coverage WHERE evidence='unknown_field' AND scope='summaries' AND json_extract(detail,'$.value')='extra'", 1L);
            Check("SELECT count(*) FROM _coverage WHERE evidence='unknown_field' AND json_extract(detail,'$.value')='metadata'", 1L);
            Check("SELECT count(*) FROM _coverage WHERE mode='drift' AND scope='transcripts' AND evidence='schema_broken' AND json_extract(detail,'$.at')='conv:9'", 1L);
            Check("SELECT count(*) FROM _coverage WHERE instr(detail,'SECRET') OR instr(detail,'jsonl') OR instr(detail,'hidden')", 0L);
            File.AppendAllText(log, updated + "\n" + revision + "\n");
            using (var next = new SegmentStreamWriter(store, AntigravitySchema.Schema, "next"))
                AntigravityCollector.Capture(next, home, true, null, CancellationToken.None);
            Check("SELECT count(*) FROM _coverage WHERE evidence='unknown_variant' AND json_extract(detail,'$.value')='FUTURE_STEP'", 2L);
            Check("SELECT count(*) FROM _coverage WHERE evidence='unknown_field' AND json_extract(detail,'$.value')='metadata'", 2L);
            File.AppendAllText(log, """
                {"step_index":null,"type":"USER_INPUT"}
                {"step_index":9,"type":null,"tool_calls":[{"name":null}]}
                """ + "\n");
            Capture();
            Check("SELECT count(*) FROM _coverage WHERE scope='transcripts' AND evidence='schema_broken'", 1L);
            File.WriteAllText(log, generic + "\n");
            Capture();
            File.AppendAllText(log, updated + "\n");
            Capture();
            Check("SELECT count(*) FROM step", 9L);
            var revised = updated.Replace("DONE", "IDLE", StringComparison.Ordinal);
            File.WriteAllText(log, generic + "\n" + revised + "\n");
            Capture();
            Check("SELECT count(*) FROM step WHERE status='IDLE'", 1L);
            Check("SELECT count(*) FROM source_file WHERE kind IN ('truncated','rewritten')", 2L);
            File.Move(log, log + ".parked");
            Capture();
            Capture();
            File.Move(log + ".parked", log);
            Capture();
            Check("SELECT group_concat(kind ORDER BY seq) FROM source_file", "initial,truncated,rewritten,missing,resumed");
            File.AppendAllText(log, """{"step_index":10,"status":"OPEN"}""" + "\n");
            Capture();
            Check("SELECT count(*) FROM _coverage WHERE evidence='schema_broken' AND json_extract(detail,'$.path')='step.type'", 1L);
            Check("SELECT status FROM step WHERE key='conv/10'", "OPEN");

            using (var source = Open(summaryPath)) Sql(source, "ALTER TABLE conversation_summaries RENAME TO unavailable");
            File.AppendAllText(log, """{"step_index":6,"type":"CHECKPOINT","content":"during schema change"}""" + "\n");
            Capture();
            Check("SELECT count(*) FROM _coverage WHERE scope='summaries' AND evidence='schema_broken' AND json_extract(detail,'$.path')='conversation_summaries'", 1L);
            Check("SELECT count(*) FROM _coverage WHERE scope='summaries' AND evidence='read_failed'", 0L);
            Check("SELECT count(*) FROM conversation WHERE op='gone' OR unknown IS NOT NULL", 0L);
            Check("SELECT content FROM step WHERE key='conv/6'", "during schema change");
            File.Move(summaryPath, summaryPath + ".original");
            File.WriteAllText(summaryPath, "corrupt SQLite header");
            File.AppendAllText(log, """{"step_index":7,"type":"CHECKPOINT","content":"during corruption"}""" + "\n");
            Capture();
            Check("SELECT count(*) FROM _coverage WHERE scope='summaries' AND evidence='read_failed'", 1L);
            Check("SELECT count(*) FROM _coverage WHERE scope='summaries' AND evidence='schema_broken'", 1L);
            Check("SELECT content FROM step WHERE key='conv/7'", "during corruption");
            File.Delete(summaryPath);
            File.Move(summaryPath + ".original", summaryPath);
            using (var source = Open(summaryPath)) Sql(source, "ALTER TABLE unavailable RENAME TO conversation_summaries");

            Directory.Move(home, home + ".away");
            using var stop = new CancellationTokenSource();
            var watch = AntigravityCollector.Watch(store, stop.Token, TimeSpan.FromMinutes(1));
            try
            {
                Directory.Move(home + ".away", home);
                using var source = Open(summaryPath);
                Sql(source, "UPDATE conversation_summaries SET title='watched'");
                await Until(() => Equals(Sql(db, "SELECT title FROM conversation WHERE title='watched'"), "watched"));
                File.AppendAllText(log, """{"step_index":8,"type":"USER_INPUT","content":"notification"}""" + "\n");
                await Until(() => Equals(Sql(db, "SELECT content FROM step WHERE key='conv/8'"), "notification"));
            }
            finally { stop.Cancel(); await watch.WaitAsync(TimeSpan.FromSeconds(5)); }
            Check("SELECT stop_reason FROM _runs ORDER BY run DESC LIMIT 1", "completed");

            // Sparse source counts must be combined once, even when they arrive in different captures.
            File.AppendAllText(log, """
                {"step_index":1,"cache_read_tokens":5}
                {"step_index":1,"input_tokens":11}
                {"step_index":11,"type":"PLANNER_RESPONSE","input_tokens":9}
                {"step_index":12,"type":"PLANNER_RESPONSE","cache_read_tokens":4}
                """ + "\n");
            Capture();
            Check("SELECT group_concat(input_tokens ORDER BY seq) FROM step WHERE key='conv/1'", "12,15,16");
            Check("SELECT count(*) FROM step WHERE key IN ('conv/11','conv/12') AND input_tokens IS NULL", 2L);
            File.AppendAllText(log, """
                {"step_index":1,"cache_read_tokens":5}
                {"step_index":1,"cache_read_tokens":5}
                {"step_index":11,"cache_read_tokens":3}
                {"step_index":12,"input_tokens":0}
                """ + "\n");
            Capture();
            Check("SELECT group_concat(input_tokens ORDER BY seq) FROM step WHERE key='conv/1'", "12,15,16");
            Check("SELECT input_tokens FROM step WHERE key='conv/11' ORDER BY seq DESC LIMIT 1", 12L);
            Check("SELECT input_tokens FROM step WHERE key='conv/12' ORDER BY seq DESC LIMIT 1", 4L);
            var lastRun = (long)Sql(db, "SELECT max(run) FROM _runs")!;
            CheckChannel(db, lastRun, "1:initial");
            CheckProgress(db, lastRun, true);

            // The final line stays byte-identical through appends, replacements and in-place rewrites.
            const string first = """{"step_index":13,"type":"PLANNER_RESPONSE","content":"v1","thinking":"private","tool_calls":[{"name":"ls"}],"error":"old"}""";
            const string done = """{"step_index":13,"status":"DONE"}""";
            var patchDir = Directory.CreateDirectory(Path.Combine(home, "brain", "patches", ".system_generated", "logs"));
            var patches = Path.Combine(patchDir.FullName, "transcript_full.jsonl");
            File.WriteAllText(patches, first + "\n");
            Capture();
            File.AppendAllText(patches, done + "\n");
            Capture();
            Check("SELECT count(*) FROM step WHERE key='patches/13'", 2L);

            void Replace(string start)
            {
                File.WriteAllText(patches + ".new", start + "\n" + done + "\n");
                File.Move(patches + ".new", patches, overwrite: true);
                Capture();
            }
            var second = first.Replace("v1", "v2", StringComparison.Ordinal);
            Replace(second);
            Check("SELECT content FROM step WHERE key='patches/13' ORDER BY seq DESC LIMIT 1", "v2");
            const string latestRaw = "SELECT raw_zstd FROM step WHERE key='patches/13' ORDER BY seq DESC LIMIT 1";
            using (var raw = JsonDocument.Parse(TranscriptSegments.Raw(db, latestRaw)))
            {
                var step = raw.RootElement;
                if (step.GetProperty("content").GetString() != "v2" || step.GetProperty("status").GetString() != "DONE" ||
                    step.GetProperty("tool_calls")[0].GetProperty("name").GetString() != "ls" || step.TryGetProperty("thinking", out _))
                    throw new Exception("Incomplete or unredacted rewritten dialogue");
            }
            var changedTool = second.Replace("\"ls\"", "\"cd\"", StringComparison.Ordinal);
            File.WriteAllText(patches, changedTool + "\n" + done + "\n");
            Capture();
            Check("SELECT tool_calls_json FROM step WHERE key='patches/13' ORDER BY seq DESC LIMIT 1", """[{"name":"cd"}]""");
            const string cleared = """{"step_index":13,"type":"PLANNER_RESPONSE","content":"v2","tool_calls":[],"error":null}""";
            Replace(cleared);
            Check("SELECT count(*) FROM step WHERE key='patches/13' AND tool_calls_json='' AND unknown='error'", 1L);
            using (var raw = JsonDocument.Parse(TranscriptSegments.Raw(db, latestRaw)))
                if (raw.RootElement.GetProperty("tool_calls").GetArrayLength() != 0 || raw.RootElement.GetProperty("error").ValueKind != JsonValueKind.Null)
                    throw new Exception("Explicit clears lost in rewritten dialogue");
            Replace(cleared);
            File.SetLastWriteTimeUtc(patches, File.GetLastWriteTimeUtc(patches).AddSeconds(2));
            Capture();
            Check("SELECT count(*) FROM step WHERE key='patches/13'", 5L);

            // In-place rewrite OPEN -> DONE -> OPEN, tool_calls [] empty string, WAL read, summary row deletion & missing DB channel,
            // and cross-segment update omitting type (retaining content + updating raw_zstd).
            {
                var rwHome = Path.Combine(root.FullName, "rw-source");
                var rwStore = Path.Combine(root.FullName, "rw-store");
                var rwDir = Directory.CreateDirectory(Path.Combine(rwHome, "brain", "c1", ".system_generated", "logs"));
                var rwLog = Path.Combine(rwDir.FullName, "transcript_full.jsonl");
                var rwSum = Path.Combine(rwHome, "conversation_summaries.db");
                Environment.SetEnvironmentVariable("ANTIGRAVITY_HOME", rwHome);
                using var walSource = Open(rwSum);
                Sql(walSource, """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE conversation_summaries(conversation_id TEXT PRIMARY KEY, parent_conversation_id TEXT, title TEXT,
                        preview TEXT, workspace_uris TEXT, agent_name TEXT, nesting_depth INTEGER, status TEXT, step_count INTEGER,
                        last_modified_time TEXT, last_user_input_time TEXT, killed);
                    INSERT INTO conversation_summaries VALUES('c1','','T','P','[]','',0,'RUNNING',1,'2026-01-31T23:59:00Z','0001-01-01 00:00:00+00:00',0);
                    """);
                var clock = DateTimeOffset.Parse("2026-01-31T23:59:00Z");
                using var writer = new SegmentStreamWriter(rwStore, AntigravitySchema.Schema, "test",
                    clockUtcMs: () => clock.ToUnixTimeMilliseconds());
                void RunAt() => AntigravityCollector.Capture(writer, rwHome, true, null, CancellationToken.None);
                File.WriteAllText(rwLog, """{"step_index":0,"type":"PLANNER_RESPONSE","status":"OPEN","content":"v1","tool_calls":[{"name":"ls"}]}""" + "\n");
                RunAt();
                File.WriteAllText(rwLog, """{"step_index":0,"type":"PLANNER_RESPONSE","status":"DONE","content":"v2","tool_calls":[]}""" + "\n");
                RunAt();
                File.WriteAllText(rwLog, """{"step_index":0,"type":"PLANNER_RESPONSE","status":"OPEN","content":"v1","tool_calls":[{"name":"ls"}]}""" + "\n");
                RunAt();
                using (var seg1 = Open(writer.CurrentPath))
                {
                    CheckChannel(seg1, writer.RunId, "1:initial");
                    CheckProgress(seg1, writer.RunId, true);
                    if (!Equals(Sql(seg1, "SELECT group_concat(status,',' ORDER BY seq) FROM step WHERE key='c1/0'"), "OPEN,DONE,OPEN"))
                        throw new Exception("In-place rewrite OPEN -> DONE -> OPEN lost final transition");
                    if (!Equals(Sql(seg1, "SELECT count(*) FROM step WHERE key='c1/0' AND tool_calls_json='' AND unknown IS NULL"), 1L))
                        throw new Exception("Empty tool_calls array should record empty string rather than unknown");
                }
                File.AppendAllText(rwLog, """
                    {"step_index":1,"type":"PLANNER_RESPONSE","input_tokens":6}
                    {"step_index":1,"cache_read_tokens":2}
                    """ + "\n");
                RunAt();
                File.Copy(rwLog, rwLog + ".new");
                File.Move(rwLog + ".new", rwLog, overwrite: true);
                RunAt();
                using (var seg1 = Open(writer.CurrentPath))
                    if (!Equals(Sql(seg1, "SELECT count(*) FROM step WHERE key='c1/1'"), 2L))
                        throw new Exception("Replacing an unchanged transcript after append replayed a step");
                File.WriteAllText(rwLog, File.ReadAllText(rwLog).Replace("\"input_tokens\":6", "\"input_tokens\":7", StringComparison.Ordinal));
                RunAt();
                using (var seg1 = Open(writer.CurrentPath))
                    if (!Equals(Sql(seg1, "SELECT group_concat(input_tokens ORDER BY seq) FROM step WHERE key='c1/1'"), "8,9"))
                        throw new Exception("An unchanged final patch masked a rewritten input count");
                // Rewritten multi-line step: non-content type must not leak into dialogue, invalid surrogate in thinking must not fail,
                // and in-place shorter rewrite (Truncated) must keep the final status and produce stable hashes.
                var extraDir = Directory.CreateDirectory(Path.Combine(rwHome, "brain", "c2", ".system_generated", "logs"));
                var extraLog = Path.Combine(extraDir.FullName, "transcript_full.jsonl");
                File.WriteAllText(extraLog, """
                    {"step_index":0,"type":"PLANNER_RESPONSE","status":"OPEN","content":"ab","thinking":"\ud800"}
                    {"step_index":0,"status":"DONE"}
                    """ + "\n");
                RunAt();
                // Shorten in place ("ab" -> "a") so JsonlReader classifies it as Truncated.
                File.WriteAllText(extraLog, """
                    {"step_index":0,"type":"PLANNER_RESPONSE","status":"OPEN","content":"a","thinking":"\ud800"}
                    {"step_index":0,"status":"DONE"}
                    """ + "\n");
                RunAt();
                using (var seg1 = Open(writer.CurrentPath))
                {
                    if (!Equals(Sql(seg1, "SELECT status FROM step WHERE key='c2/0' AND status IS NOT NULL ORDER BY seq DESC LIMIT 1"), "DONE"))
                        throw new Exception("In-place shorter rewrite lost final status");
                    if (!Equals(Sql(seg1, "SELECT content FROM step WHERE key='c2/0' AND content IS NOT NULL ORDER BY seq DESC LIMIT 1"), "a"))
                        throw new Exception("In-place shorter rewrite lost updated content");
                }
                // Truncate to first line, append second line back, then replace with identical bytes -> no extra row.
                File.WriteAllText(extraLog, "{\"step_index\":0,\"type\":\"PLANNER_RESPONSE\",\"status\":\"OPEN\",\"content\":\"a\",\"thinking\":\"\\ud800\"}\n");
                RunAt();
                File.AppendAllText(extraLog, "{\"step_index\":0,\"status\":\"DONE\"}\n");
                RunAt();
                long beforeIdenticalReplace;
                using (var seg1 = Open(writer.CurrentPath))
                    beforeIdenticalReplace = (long)Sql(seg1, "SELECT count(*) FROM step WHERE key='c2/0'")!;
                File.Copy(extraLog, extraLog + ".same");
                File.Move(extraLog + ".same", extraLog, overwrite: true);
                RunAt();
                using (var seg1 = Open(writer.CurrentPath))
                    if (!Equals(Sql(seg1, "SELECT count(*) FROM step WHERE key='c2/0'"), beforeIdenticalReplace))
                        throw new Exception("Identical replace after truncate + append wrote an extra step row");
                // Replace with GENERIC content followed by PLANNER_RESPONSE -> GENERIC content must not leak.
                File.WriteAllText(extraLog + ".gen", """
                    {"step_index":1,"type":"GENERIC","content":"tool output"}
                    {"step_index":1,"type":"PLANNER_RESPONSE","status":"DONE"}
                    """ + "\n");
                File.Move(extraLog + ".gen", extraLog, overwrite: true);
                RunAt();
                using (var seg1 = Open(writer.CurrentPath))
                {
                    if (Sql(seg1, "SELECT content FROM step WHERE key='c2/1' ORDER BY seq DESC LIMIT 1") is not DBNull)
                        throw new Exception("Replaced GENERIC content leaked into PLANNER_RESPONSE");
                    var rawGen = TranscriptSegments.Raw(seg1, "SELECT raw_zstd FROM step WHERE key='c2/1' ORDER BY seq DESC LIMIT 1");
                    if (rawGen.Contains("tool output", StringComparison.Ordinal))
                        throw new Exception("Replaced GENERIC content leaked into raw_zstd");
                }
                // Roll over to next month, then append revision omitting "type".
                clock = clock.AddDays(1);
                File.AppendAllText(rwLog, """{"step_index":0,"content":"revised-next-month"}""" + "\n");
                File.AppendAllText(rwLog, """{"step_index":1,"cache_read_tokens":5}""" + "\n");
                // Delete conversation row in WAL DB and capture.
                Sql(walSource, "DELETE FROM conversation_summaries WHERE conversation_id='c1'");
                RunAt();
                using (var seg2 = Open(writer.CurrentPath))
                {
                    if (!Equals(Sql(seg2, "SELECT content FROM step WHERE key='c1/0' ORDER BY seq DESC LIMIT 1"), "revised-next-month"))
                        throw new Exception("Cross-segment update without type lost dialogue content");
                    if (!Equals(Sql(seg2, "SELECT input_tokens FROM step WHERE key='c1/1'"), 12L))
                        throw new Exception("Cross-segment update lost the uncached input count");
                    var rawNext = TranscriptSegments.Raw(seg2, "SELECT raw_zstd FROM step WHERE key='c1/0' ORDER BY seq DESC LIMIT 1");
                    if (!rawNext.Contains("revised-next-month", StringComparison.Ordinal))
                        throw new Exception("Cross-segment update without type failed to update raw_zstd");
                    if (!Equals(Sql(seg2, "SELECT count(*) FROM conversation WHERE key='c1' AND op='gone'"), 1L))
                        throw new Exception("Deleted summary row did not retire conversation");
                }
                walSource.Close();
                File.Move(rwSum, rwSum + ".away");
                RunAt();
                RunAt();
                using (var seg2 = Open(writer.CurrentPath))
                {
                    CheckChannel(seg2, writer.RunId, "1:initial,0:missing");
                    CheckProgress(seg2, writer.RunId, false);
                }
                writer.Stop();
                using (var restart = new SegmentStreamWriter(rwStore, AntigravitySchema.Schema, "test",
                    clockUtcMs: () => clock.ToUnixTimeMilliseconds()))
                {
                    void Poll() => AntigravityCollector.Capture(restart, rwHome, true, null, CancellationToken.None);
                    Poll();
                    Poll();
                    using var seg2 = Open(restart.CurrentPath);
                    CheckChannel(seg2, restart.RunId, "0:missing");
                    CheckProgress(seg2, restart.RunId, false);
                    File.Move(rwSum + ".away", rwSum);
                    Poll();
                    Poll();
                    CheckChannel(seg2, restart.RunId, "0:missing,1:recovered");
                    CheckProgress(seg2, restart.RunId, true);
                }
                TranscriptSegments.Validate(rwStore, "antigravity");
            }

            TranscriptSegments.Validate(store, "antigravity");
            Console.WriteLine("PASS: summaries, transcript patches, redaction, replay, watch recreation and cancellation");

            void Check(string sql, object expected)
            {
                var actual = Sql(db, sql);
                if (!Equals(actual, expected)) throw new Exception($"{sql}: expected {expected}, got {actual}");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTIGRAVITY_HOME", oldHome);
            DirectoryPaths.DeleteTreeWithSegments(root);
        }

        static void CheckChannel(SqliteConnection db, long run, string expected)
        {
            var events = Sql(db, $"SELECT group_concat(available || ':' || reason ORDER BY seq) FROM channel WHERE run={run} AND name='summaries' AND mode='poll'");
            if (!Equals(events, expected)) throw new Exception($"Summaries channel in run {run}: expected {expected}, got {events}");
        }

        static void CheckProgress(SqliteConnection db, long run, bool available)
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT scope,value_json FROM _progress";
            using var rows = command.ExecuteReader();
            var found = false;
            while (rows.Read())
            {
                using var doc = JsonDocument.Parse(rows.GetString(1));
                if (rows.GetString(0) != "summaries:state") continue;
                found = true;
                var state = doc.RootElement;
                if (state.GetProperty("run").GetInt64() != run || state.GetProperty("available").GetBoolean() != available)
                    throw new Exception($"Unexpected summaries state: {state}");
            }
            if (!found) throw new Exception("Missing summaries progress");
        }

        static SqliteConnection Open(string path)
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            return db;
        }

        static object? Sql(SqliteConnection db, string sql)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }

        static async Task Until(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!condition()) await Task.Delay(30, timeout.Token);
        }
    }
}
