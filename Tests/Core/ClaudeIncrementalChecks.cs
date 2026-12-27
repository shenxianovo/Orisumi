using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Collectors.Claude;
using Orisumi.Core;

internal static class ClaudeIncrementalChecks
{
    internal static async Task Run()
    {
        var originalHome = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        try
        {
            using (var malformed = new Fixture())
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", malformed.Home);
                File.WriteAllText(malformed.Log, """
                    {"\ud800":0,"type":"custom-title","sessionId":"s","parentSessionId":null,"customTitle":"ok"}
                    {"type":"system","sessionId":"s","uuid":"a","subtype":"\ud800"}
                    {"type":"user","sessionId":"s","uuid":"b","message":{"content":"visible"},"\ud800":1}
                    """ + "\n");
                ClaudeCollector.Capture(malformed.Store);
                Equal(malformed.Text("SELECT custom_title FROM session"), "ok", "Undecodable key preserves title");
                Equal(malformed.Number("SELECT count(*) FROM event"), 2L, "Undecodable names preserve events");
                Equal(malformed.Number("SELECT json_extract(value_json,'$.File.Offset') FROM _progress WHERE scope LIKE 'cursor:%'"),
                    new FileInfo(malformed.Log).Length, "Cursor advances past undecodable names");
                Equal(malformed.Text("SELECT group_concat(json_extract(detail,'$.fp')) FROM _coverage"),
                    "claude:broken:undecodable_key", "One fixed diagnostic for undecodable keys and discriminators");
            }
            using (var names = new Fixture())
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", names.Home);
                File.WriteAllText(names.Log, """
                    {"type":"assistant","sessionId":"s","uuid":"a","123456":1,"/private/a":2,"k/secret":3,"k\n":4,"_safe.y-z":5}
                    {"type":"system","sessionId":"s","uuid":"b","subtype":"123456"}
                    {"type":"private/secret"}
                    """ + "\n");
                ClaudeCollector.Capture(names.Store);
                Equal(names.Text("SELECT group_concat(json_extract(detail,'$.value')) FROM _coverage"), "_safe.y-z", "Only static names enter drift");
                Equal(names.Number("SELECT count(*) FROM _coverage WHERE evidence='schema_broken' AND json_extract(detail,'$.value') IS NULL"),
                    2L, "Invalid discriminators are broken without their value");
                Equal(names.Number("SELECT count(*) FROM _coverage WHERE instr(detail,'123456') OR instr(detail,'private') OR instr(detail,'secret') OR instr(detail,'\n')"),
                    0L, "No dynamic keys even in shape");
            }
            using (var optional = new Fixture())
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", optional.Home);
                File.WriteAllText(optional.Log, """
                    {"type":"assistant","sessionId":"s","uuid":"a","message":{"usage":null}}
                    {"type":"assistant","sessionId":"s","uuid":"b","message":{"usage":1}}
                    {"type":"assistant","sessionId":"s","uuid":"c","message":{"model":"<synthetic>","usage":{}}}
                    {"type":"assistant","sessionId":"s","uuid":"d","message":{"id":null,"usage":{"input_tokens":null,"output_tokens":null}}}
                    {"type":"system","sessionId":"s","uuid":"e","subtype":null}
                    {"type":null}
                    """ + "\n");
                ClaudeCollector.Capture(optional.Store);
                Equal(optional.Number("SELECT count(*) FROM _coverage"), 0L, "Null discriminators and optional usage");
                File.AppendAllText(optional.Log, """{"type":"system","sessionId":"s","uuid":"f"}""" + "\n");
                ClaudeCollector.Capture(optional.Store);
                Equal(optional.Text("SELECT json_extract(detail,'$.path') FROM _coverage"), "system.subtype", "Missing discriminator");
            }
            using (var lineage = new Fixture())
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", lineage.Home);
                var subagents = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(lineage.Log)!, "s", "subagents")).FullName;
                File.WriteAllText(lineage.Log, """
                    {"type":"derived-from","v":1,"sessionId":"s","sessions":[{"type":"claude_code_session","id":"old","via":"clear"}]}
                    {"type":"user","sessionId":"s","uuid":"u1","version":"1","message":{"content":"first"}}
                    {"type":"derived-from","v":1,"sessionId":"s","sessions":[{"type":"claude_code_session","id":"old","via":"clear"},{"type":"claude_code_session","id":"s","via":"compact"}]}
                    {"type":"user","sessionId":"s","uuid":"u2","version":"2","message":{"content":"second"}}
                    {"type":"user","sessionId":"s","uuid":"u1","version":"1","rowSource":"copy","message":{"content":"first"}}
                    {"type":"derived-from","v":1,"sessionId":"alone","sessions":[{"type":"claude_code_session","id":"alone","via":"compact"}]}
                    {"type":"continued-in","sessionId":"s","continuedInSessionId":"next"}
                    """ + "\n");
                File.WriteAllText(Path.Combine(subagents, "agent-a.jsonl"), """
                    {"type":"fork-context-ref","agentId":"a","parentSessionId":"s","parentLastUuid":"u1","contextLength":1}
                    {"type":"user","sessionId":"s","uuid":"side","version":"1","isSidechain":true,"message":{"content":"task"}}
                    """ + "\n");
                ClaudeCollector.Capture(lineage.Store);
                Equal(lineage.Text("SELECT group_concat(derived_from,'|') FROM session"), """[{"id":"old","via":"clear"}]""",
                    "Ancestors are recorded once, without the session itself");
                Equal(lineage.Text("SELECT group_concat(client_version ORDER BY seq) FROM session"), "1,2",
                    "Copied rows and subagent files do not move the version back");
                Equal(lineage.Number("SELECT count(*) FROM _coverage"), 0L, "Lineage records are declared");
            }
            using (var pulls = new Fixture())
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", pulls.Home);
                static string Link(int number, int minute) => "{\"type\":\"pr-link\",\"sessionId\":\"s\",\"prNumber\":" + number +
                    ",\"prUrl\":\"https://example.test/o/r/pull/" + number + "\",\"prRepository\":\"o/r\",\"timestamp\":\"2026-01-01T00:0" + minute + ":00Z\"}\n";
                File.WriteAllText(pulls.Log, Link(2, 0) + Link(2, 1) + Link(1, 2));
                ClaudeCollector.Capture(pulls.Store);
                File.AppendAllText(pulls.Log, Link(2, 3));
                ClaudeCollector.Capture(pulls.Store);
                Equal(pulls.Text("SELECT group_concat(session||' '||repository||' '||number||' '||linked_at, '|' ORDER BY seq) FROM pull_request"),
                    "s o/r 2 1767225600000|s o/r 1 1767225720000", "Each pull request once per session, at its first link");
                Equal(pulls.Number("SELECT count(*) FROM _coverage"), 0L, "Pull request links are declared");
                File.AppendAllText(pulls.Log, """{"type":"pr-link","sessionId":"s","prNumber":3}""" + "\n");
                ClaudeCollector.Capture(pulls.Store);
                Equal(pulls.Text("SELECT json_extract(detail,'$.fp') FROM _coverage"), "claude:broken:pr-link.prUrl", "A link without its URL is broken");
            }
            using (var stops = new Fixture())
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", stops.Home);
                File.WriteAllText(stops.Log, """
                    {"type":"user","sessionId":"s","uuid":"denied","toolDenialKind":"user-rejected","message":{"content":[{"type":"tool_result","tool_use_id":"t","is_error":true,"content":"rejected"}]}}
                    {"type":"user","sessionId":"s","uuid":"mid","interruptedMessageId":"msg_1","message":{"content":[{"type":"text","text":"[Request interrupted by user]"}]}}
                    {"type":"user","sessionId":"s","uuid":"brief","promptSource":"sdk","hostSaysNotTyped":true,"message":{"content":"task from another session"}}
                    {"type":"user","sessionId":"s","uuid":"spawned","promptSource":"sdk","entrypoint":"claude-desktop","entrypointInherited":true,"message":{"content":"task from a program inside the app"}}
                    {"type":"user","sessionId":"s","uuid":"picture","promptSource":"sdk","entrypoint":"claude-desktop","entrypointInherited":true,"message":{"content":[{"type":"image","source":{}},{"type":"text","text":"look"}]}}
                    {"type":"user","sessionId":"s","uuid":"nested","promptSource":"typed","entrypoint":"claude-desktop","entrypointInherited":true,"message":{"content":"typed in a terminal inside the app"}}
                    {"type":"user","sessionId":"s","uuid":"early","interruptedByCancel":true,"message":{"content":[{"type":"text","text":"[Request interrupted by user]"}]}}
                    {"type":"assistant","sessionId":"s","uuid":"limit","apiError":"usage_limit_reached","message":{"model":"<synthetic>","content":[{"type":"text","text":"limit"}]}}
                    {"type":"assistant","sessionId":"s","uuid":"network","apiError":"connection_failed","message":{"model":"<synthetic>","content":[{"type":"text","text":"retry"}]}}
                    {"type":"user","sessionId":"s","uuid":"note","isMeta":true,"usageLimitNote":"wrap_up","message":{"content":"wrap up"}}
                    """ + "\n");
                ClaudeCollector.Capture(stops.Store);
                Equal(stops.Text("SELECT json_extract(content,'$.tools[0].denial_kind') FROM event WHERE uuid='denied'"), "user-rejected", "Tool denial");
                Equal(stops.Text("SELECT json_remove(content,'$.parts') FROM event WHERE uuid='mid'"), """{"interrupted_message_id":"msg_1"}""", "Interrupted reply");
                Equal(stops.Text("SELECT json_remove(content,'$.parts') FROM event WHERE uuid='brief'"), """{"not_typed":true}""", "Prompt supplied by the host");
                Equal(stops.Text("SELECT json_remove(content,'$.parts') FROM event WHERE uuid='spawned'"), """{"not_typed":true}""", "Prompt sent by a program that inherited the app's entrypoint");
                Equal(stops.Text("SELECT content FROM event WHERE uuid='picture'"), """{"parts":[{"type":"image"},{"type":"text","text":"look"}],"not_typed":true}""", "The same with a picture first");
                Equal(stops.Text("SELECT json_remove(content,'$.parts') FROM event WHERE uuid='nested'"), "{}", "Typed prompt with an inherited entrypoint");
                Equal(stops.Text("SELECT json_remove(content,'$.parts') FROM event WHERE uuid='early'"), """{"interrupted_by_cancel":true}""", "Cancelled before a reply");
                Equal(stops.Text("SELECT json_remove(content,'$.parts') FROM event WHERE uuid='limit'"), """{"api_error":"usage_limit_reached"}""", "Usage limit");
                Equal(stops.Text("SELECT json_remove(content,'$.parts') FROM event WHERE uuid='network'"), "{}", "Service errors stay plain text");
                Equal(stops.Text("SELECT content FROM event WHERE uuid='note'"), """{"usage_limit_note":"wrap_up"}""", "Hidden notice keeps only its marker");
                Equal(stops.Number("SELECT count(*) FROM _coverage"), 0L, "Stops are declared");
                File.AppendAllText(stops.Log, """{"type":"assistant","sessionId":"s","uuid":"new","apiError":"new_limit","message":{"content":"x"}}""" + "\n");
                ClaudeCollector.Capture(stops.Store);
                Equal(stops.Text("SELECT json_extract(detail,'$.fp') FROM _coverage"), "claude:variant:assistant.apiError=new_limit", "New error kinds surface");
            }
            using (var mixed = new Fixture())
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", mixed.Home);
                File.WriteAllText(mixed.Log, """
                    {"type":"user","sessionId":"s","uuid":"string","message":{"content":"plain"}}
                    {"type":"user","sessionId":"s","uuid":"ordered","message":{"content":[{"type":"text","text":"before"},{"type":"image","source":{"type":"base64","media_type":"image/png","data":"QUJD"}},{"type":"text","text":"after"},{"type":"document","title":"T","source":{"type":"file","file_id":"file_1"}},{"type":"image","source":{"type":"url","url":"https://example.test/a?sig=x"}}]}}
                    {"type":"user","sessionId":"s","uuid":"docs","message":{"content":[{"type":"text","text":"read"},{"type":"document","title":"A","context":"one"},{"type":"document","title":"B","citations":{"enabled":true}}]}}
                    {"type":"assistant","sessionId":"s","uuid":"reply","message":{"id":"r","content":[{"type":"thinking","thinking":"private","signature":"sig"},{"type":"text","text":"checking"},{"type":"tool_use","id":"t1","name":"Read","input":{"path":"a"}},{"type":"tool_use","id":"t2","name":"List","input":{}},{"type":"text","text":"done"}]}}
                    {"type":"user","sessionId":"s","uuid":"aside","promptSource":"typed","message":{"content":[{"type":"text","text":"note"},{"type":"tool_result","tool_use_id":"t2","content":"output"},{"type":"tool_result","tool_use_id":"t3","is_error":true,"content":[{"type":"text","text":"denied"}]}]}}
                    {"type":"user","sessionId":"s","uuid":"result","message":{"content":[{"type":"tool_result","tool_use_id":"t1","is_error":false,"content":"output"},{"type":"text","text":"boilerplate"}]}}
                    {"type":"user","sessionId":"s","uuid":"hidden","isMeta":true,"message":{"content":[{"type":"text","text":"reminder"},{"type":"image","source":{}}]}}
                    {"type":"user","sessionId":"s","uuid":"broken","message":{"content":[{"type":"text","text":"ok"},{"type":"text","text":"\ud83d"}]}}
                    """ + "\n");
                ClaudeCollector.Capture(mixed.Store);
                string Content(string uuid) => mixed.Text($"SELECT content FROM event WHERE uuid='{uuid}'");
                Equal(Content("string"), """{"parts":[{"type":"text","text":"plain"}]}""", "String content is one text part");
                Equal(Content("ordered"), """{"parts":[{"type":"text","text":"before"},{"type":"image"},{"type":"text","text":"after"},{"type":"document","ref":"file_1","title":"T"},{"type":"image"}]}""",
                    "Every visible block in order, without media bytes or links");
                Equal(Content("docs"), """{"parts":[{"type":"text","text":"read"},{"type":"document","title":"A","context":"one"},{"type":"document","title":"B","citations":{"enabled":true}}]}""",
                    "Document metadata belongs to each part");
                Equal(Content("reply"), """
                    {"parts":[{"type":"text","text":"checking"},{"type":"text","text":"done"}],"tools":[{"type":"tool_use","index":2,"id":"t1","name":"Read","input":{"path":"a"}},{"type":"tool_use","index":3,"id":"t2","name":"List","input":{}}]}
                    """, "Tool indices include preceding thinking and text blocks");
                Equal(mixed.Number("""
                    SELECT count(*) FROM event WHERE uuid='aside' AND prompt_source IS NULL AND raw_zstd IS NULL
                        AND json_extract(content,'$.parts[0].text')='note' AND json_extract(content,'$.tools[0].index')=1
                        AND json_extract(content,'$.tools[0].id')='t2' AND json_extract(content,'$.tools[0].content_length')=6
                        AND json_extract(content,'$.tools[1].id')='t3' AND json_extract(content,'$.tools[1].error_text')='denied'
                        AND content NOT LIKE '%output%'
                    """), 1L, "Text followed by tool results keeps both results and is not typed input");
                Equal(mixed.Number("""
                    SELECT count(*) FROM event WHERE uuid='result' AND json_extract(content,'$.parts[0].text')='boilerplate'
                        AND json_extract(content,'$.tools[0].index')=0 AND json_extract(content,'$.tools[0].content_length')=6
                        AND raw_zstd IS NULL
                    """), 1L, "Text following a tool result is still visible");
                Equal(mixed.Number("SELECT content IS NULL AND raw_zstd IS NULL FROM event WHERE uuid='hidden'"), 1L, "Hidden prompts have no parts");
                Equal(Content("broken"), """{"parts":[{"type":"text","text":"ok"},{"type":"text"}]}""", "An undecodable later block does not stop the import");
                using var db = new SqliteConnection($"Data Source={TranscriptSegments.Latest(mixed.Store, "claude")};Pooling=False");
                db.Open();
                using var raw = JsonDocument.Parse(TranscriptSegments.Raw(db, "SELECT raw_zstd FROM event WHERE uuid='ordered'"));
                Equal(raw.RootElement.GetProperty("message").GetProperty("content")[1].GetProperty("source").GetProperty("data").GetString(), "QUJD",
                    "Media stays in the raw record");
                using var parts = JsonDocument.Parse(Content("ordered"));
                Equal(MessageParts.Text(parts.RootElement.GetProperty("parts")), "before\n[image]\nafter\n[document]\n[image]", "Parts render in order");
                using var odd = JsonDocument.Parse("""[{"type":"audio_transcript","text":"said"},{"type":"future","text":"x"},{"type":"text"},{"type":1},{"type":"text","text":"\ud83d"},null,"x"]""");
                Equal(MessageParts.Text(odd.RootElement), "said", "Unknown and malformed parts are skipped");
                Equal(MessageParts.Text(default) + MessageParts.Text(odd.RootElement[0]), "", "Parts that are not an array render nothing");
            }
            using (var drift = new Fixture())
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", drift.Home);
                const string variant = """{"type":"future-link","sessionId":"s","link":"SECRET"}""";
                File.WriteAllText(drift.Log, variant + "\n");
                ClaudeCollector.Capture(drift.Store);
                File.AppendAllText(drift.Log, variant + "\n" + """
                    {"type":"queue-operation","sessionId":"s","uuid":"q"}
                    {"type":"file-history-snapshot","secret":"SECRET"}
                    {"type":"api-request-start"}
                    """ + "\n");
                ClaudeCollector.Capture(drift.Store);
                Equal(drift.Number("SELECT count(*) FROM _coverage"), 1L, "Only one unknown variant and no ignored records");
                Equal(drift.Number("""
                    SELECT count(*) FROM _coverage WHERE mode='drift' AND scope='project_logs' AND evidence='unknown_variant'
                      AND json_extract(detail,'$.fp')='claude:variant:type=future-link'
                      AND json_extract(detail,'$.shape.link')='str'
                      AND json_extract(detail,'$.at')=(SELECT key||':1' FROM source_file)
                    """), 1L, "New record without UUID gets a location and shape");
                Equal(drift.Number("SELECT count(*) FROM event"), 0L, "Ignored rows and rows without UUID remain skipped");
                File.AppendAllText(drift.Log, """
                    {"type":"user","uuid":"u","message":{"content":"SECRET"}}
                    {"type":"assistant","sessionId":"s","message":{"id":"r","content":"SECRET","usage":{"input_tokens":1}}}
                    {"type":"assistant","sessionId":"s","uuid":"a","interruptedByCancel":true,"wireToolInputs":{"SECRET-id":{"/SECRET/path":"SECRET"}},"message":{"content":[{"type":"thinking"},{"type":"text","text":"SECRET"},{"type":"future-block"}]}}
                    {"type":"user","sessionId":"s","uuid":"u2","origin":{"kind":"bot"},"message":{"content":"SECRET"}}
                    {"type":"user","sessionId":"s","uuid":"u3","origin":{"kind":null},"message":{"content":"SECRET"}}
                    {"type":"system","sessionId":"s","uuid":"s1","subtype":"new-subtype"}
                    {"type":"attachment","sessionId":"s","uuid":"f","attachment":{"type":"new-attachment"}}
                    """ + "\n");
                ClaudeCollector.Capture(drift.Store);
                Equal(drift.Number("SELECT count(*) FROM _coverage WHERE evidence='schema_broken'"), 3L, "No session, UUID or output token count");
                Equal(drift.Text("SELECT group_concat(json_extract(detail,'$.value') ORDER BY seq) FROM _coverage WHERE evidence='unknown_variant'"),
                    "future-link,future-block,bot,new-subtype,new-attachment", "Each discriminator, including trailing blocks");
                Equal(drift.Number("SELECT count(*) FROM _coverage WHERE evidence='unknown_field' AND json_extract(detail,'$.fp')='claude:field:assistant.interruptedByCancel'"),
                    1L, "New assistant field");
                Equal(drift.Number("SELECT count(*) FROM _coverage WHERE instr(detail,'SECRET') OR instr(detail,'jsonl')"), 0L, "No content, map keys or paths");
                File.AppendAllText(drift.Log, variant + "\n");
                using var writer = new SegmentStreamWriter(drift.Store, ClaudeSchema.Schema, "next");
                ClaudeCollector.Capture(writer, null);
                Equal(drift.Number("SELECT count(*) FROM _coverage WHERE json_extract(detail,'$.fp')='claude:variant:type=future-link'"), 2L,
                    "A new collector identity reports the same variant once");
            }
            using var fixture = new Fixture();
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", fixture.Home);
            var titleA = Title("A");
            File.WriteAllText(fixture.Log, titleA);
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM session"), 0L, "An unterminated record must wait for its newline");
            File.AppendAllText(fixture.Log, "\n");
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM session"), 1L, "Completed line imported once");
            File.AppendAllText(fixture.Log, Title("B") + "\n" + titleA + "\n");
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Text("SELECT GROUP_CONCAT(custom_title ORDER BY seq) FROM session"), "A,B,A", "A to B to A preserved");
            var offset = fixture.Number("SELECT json_extract(value_json,'$.File.Offset') FROM _progress WHERE scope LIKE 'cursor:%'");
            Equal(offset, new FileInfo(fixture.Log).Length, "Cursor at last complete newline");
            Equal(ClaudeCollector.Capture(fixture.Store).Contains("0 records parsed, 0 transcript bytes read"), true, "Unchanged file is not read");

            var renamed = Path.Combine(Path.GetDirectoryName(fixture.Log)!, "moved.jsonl");
            File.Move(fixture.Log, renamed);
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM session"), 3L, "Rename does not replay facts");
            Equal(fixture.Number("SELECT COUNT(*) FROM _progress WHERE scope LIKE 'cursor:%'"), 1L, "Rename keeps physical file identity");
            var replacement = renamed + ".tmp";
            File.Copy(renamed, replacement);
            File.Move(replacement, renamed, overwrite: true);
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM session"), 3L, "Same-path replacement deduplicates copied history");
            Equal(fixture.Number("SELECT COUNT(*) FROM source_file WHERE kind='replaced'"), 1L, "Replacement recorded");

            File.WriteAllText(renamed, titleA + "\n");
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM session"), 3L, "Truncated historical prefix does not reapply old title");
            Equal(fixture.Number("SELECT COUNT(*) FROM source_file WHERE kind='truncated'"), 1L, "Truncation recorded");
            File.AppendAllText(renamed, Title("C") + "\n{\"type\":\"future\"}\n{broken}\n");
            ExpectFailure(() => ClaudeCollector.Capture(fixture.Store));
            Equal(fixture.Number("SELECT COUNT(*) FROM session"), 3L, "Failed import rolls back earlier records");
            Equal(fixture.Number("SELECT COUNT(*) FROM _coverage WHERE mode='drift'"), 0L, "Failed import rolls back diagnostics");
            Equal(fixture.Number("SELECT COUNT(*) FROM _progress WHERE scope LIKE 'drift:%'"), 0L, "Failed import rolls back drift deduplication");
            Equal(fixture.Number("SELECT json_extract(value_json,'$.File.Offset') FROM _progress WHERE scope LIKE 'cursor:%'"), (long)System.Text.Encoding.UTF8.GetByteCount(titleA + "\n"), "Failed import retains committed cursor");
            Equal(fixture.Number("SELECT COUNT(*) FROM _coverage WHERE scope='project_logs' AND evidence='read_failed'"), 1L, "Failure evidence survives rollback");
            File.WriteAllText(renamed, titleA + "\n" + Title("C") + "\n");
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM session"), 4L, "Retry imports the valid new record once");

            fixture.Execute("CREATE TRIGGER reject_cursor BEFORE UPDATE ON _progress WHEN NEW.scope LIKE 'cursor:%' BEGIN SELECT RAISE(ABORT,'cursor failure'); END");
            File.AppendAllText(renamed, Title("D") + "\n");
            ExpectFailure(() => ClaudeCollector.Capture(fixture.Store));
            Equal(fixture.Number("SELECT COUNT(*) FROM session"), 4L, "Cursor commit failure rolls back facts");
            fixture.Execute("DROP TRIGGER reject_cursor");
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM session"), 5L, "Retry after cursor failure succeeds once");

            File.Move(renamed, fixture.Log);
            ClaudeCollector.Capture(fixture.Store);
            var archived = Path.Combine(Path.GetDirectoryName(fixture.Log)!, "z-archive.jsonl");
            File.Move(fixture.Log, archived);
            File.WriteAllText(fixture.Log, Title("E") + "\n");
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM _progress WHERE scope LIKE 'cursor:%'"), 2L, "Rotation retains old file and creates new file cursor");
            Equal(fixture.Text("SELECT custom_title FROM session WHERE custom_title IS NOT NULL ORDER BY seq DESC LIMIT 1"), "E", "Rotated archive cannot overwrite new facts");

            using var watchStop = new CancellationTokenSource();
            var runsBeforeWatch = fixture.Number("SELECT COUNT(*) FROM _runs");
            var watching = ClaudeCollector.Watch(fixture.Store, watchStop.Token);
            await Until(() => fixture.Number("SELECT COUNT(*) FROM _runs WHERE stopped_at IS NULL AND confirmed_until_at IS NOT NULL") == 1);
            Equal(fixture.Number("SELECT COUNT(*) FROM _runs WHERE stopped_at IS NULL"), 1L, "Resident run remains open after startup");
            File.AppendAllText(fixture.Log, Title("F") + "\n");
            await Until(() => fixture.Text("SELECT custom_title FROM session WHERE custom_title IS NOT NULL ORDER BY seq DESC LIMIT 1") == "F");
            Equal(fixture.Number("SELECT COUNT(*) FROM _runs"), runsBeforeWatch + 1, "Startup and append share one run");
            Equal(fixture.Number("SELECT COUNT(DISTINCT run) FROM session WHERE seq=(SELECT MAX(seq) FROM session) AND run=(SELECT MAX(run) FROM _runs)"), 1L, "Appended fact belongs to the resident run");
            watchStop.Cancel();
            await watching;
            Equal(fixture.Text("SELECT stop_reason FROM _runs ORDER BY run DESC LIMIT 1"), "completed", "Cancellation closes the resident run");

            var outside = Path.Combine(fixture.Home, "parked.jsonl");
            File.Move(fixture.Log, outside);
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM source_file WHERE kind='missing'"), 1L, "Missing source has explicit evidence");
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM source_file WHERE kind='missing'"), 1L, "Missing state is not repeated");
            File.Move(outside, fixture.Log);
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM source_file WHERE kind='resumed'"), 1L, "Returning file resumes its identity");
            var beforeRewrite = fixture.Number("SELECT COUNT(*) FROM session");
            File.WriteAllText(fixture.Log, Title("E") + "\n" + Title("G") + "\n");
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Text("SELECT custom_title FROM session WHERE custom_title IS NOT NULL ORDER BY seq DESC LIMIT 1"), "G", "Same-size rewrite is observed");
            Equal(fixture.Number("SELECT COUNT(*) FROM session"), beforeRewrite + 1, "Rewrite replays existing records without duplicates");
            Equal(fixture.Number("SELECT COUNT(*) FROM source_file WHERE kind='rewritten'"), 1L, "Rewrite records discontinuity");

            TranscriptSegments.Validate(fixture.Store, "claude");
            DirectoryPaths.DeleteTreeWithSegments(new DirectoryInfo(Path.GetDirectoryName(TranscriptSegments.Latest(fixture.Store, "claude")!)!));
            ClaudeCollector.Capture(fixture.Store);
            Equal(fixture.Number("SELECT COUNT(*) FROM _progress WHERE scope LIKE 'cursor:%'"), 2L, "Output database replacement establishes new cursors");
            Equal(fixture.Number("SELECT COUNT(*) FROM _runs"), 1L, "Rebuilt output records fresh import");

            using var recoveryStop = new CancellationTokenSource();
            var beforeWatching = fixture.Number("SELECT COUNT(*) FROM _runs");
            var recovering = ClaudeCollector.Watch(fixture.Store, recoveryStop.Token);
            await Until(() => fixture.Number("SELECT COUNT(*) FROM _runs WHERE stopped_at IS NULL AND confirmed_until_at IS NOT NULL") == 1);
            var confirmed = fixture.Number("SELECT confirmed_until_at FROM _runs WHERE stopped_at IS NULL");
            Directory.Move(fixture.Home, fixture.Home + "-away");
            await Until(() => fixture.Number("SELECT COUNT(*) FROM _coverage WHERE scope='project_logs' AND evidence='read_failed'") > 0);
            Equal(fixture.Number("SELECT confirmed_until_at FROM _runs WHERE stopped_at IS NULL"), confirmed,
                "Failed round leaves the resident run open at the previous confirmation");
            Equal(fixture.Number("SELECT COUNT(*) FROM _coverage WHERE scope='project_logs' AND evidence='read_failed' AND run=(SELECT MAX(run) FROM _runs)"), 1L,
                "Failed round has separate coverage linked to the active run");
            File.AppendAllText(Path.Combine(fixture.Home + "-away", "projects/project/session.jsonl"), Title("H") + "\n");
            Directory.Move(fixture.Home + "-away", fixture.Home);
            await Until(() => fixture.Text("SELECT custom_title FROM session WHERE custom_title IS NOT NULL ORDER BY seq DESC LIMIT 1") == "H");
            File.AppendAllText(fixture.Log, Title("I") + "\n");
            await Until(() => fixture.Text("SELECT custom_title FROM session WHERE custom_title IS NOT NULL ORDER BY seq DESC LIMIT 1") == "I");
            Equal(fixture.Number("SELECT COUNT(*) FROM _runs"), beforeWatching + 1, "Failure and recovery share one run");
            Equal(fixture.Number("SELECT confirmed_until_at FROM _runs WHERE stopped_at IS NULL") > confirmed, true,
                "Recovery advances the same confirmation");
            recoveryStop.Cancel();
            await recovering;

            using var large = new Fixture();
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", large.Home);
            File.WriteAllText(large.Log, new JsonObject { ["type"] = "ignored", ["content"] = new string('x', 300_000) }.ToJsonString() + "\n" + titleA + "\n");
            ClaudeCollector.Capture(large.Store);
            File.AppendAllText(large.Log, Title("B") + "\n");
            var appended = ClaudeCollector.Capture(large.Store);
            Equal(appended.Contains($"1 records parsed, {System.Text.Encoding.UTF8.GetByteCount(Title("B") + "\n")} transcript bytes read"),
                true, "Append parses only the new record");

            File.AppendAllText(large.Log, """
                {"type":"assistant","sessionId":"usage-only","message":{"id":"r1","role":"assistant","model":"model","content":[{"type":"text","text":"No UUID."}],"usage":{"input_tokens":1,"output_tokens":2}}}
                {"type":"assistant","sessionId":"usage-only","uuid":"hidden","parentUuid":null,"message":{"id":"r2","role":"assistant","model":"model","content":[{"type":"tool_use","name":"Read","id":"tool-1","input":{"file_path":"example.txt"}}],"usage":{"input_tokens":1,"output_tokens":2}}}
                """ + "\n");
            ClaudeCollector.Capture(large.Store);
            Equal(large.Number("SELECT COUNT(*) FROM usage"), 2L, "Usage survives missing UUID or invisible content");
            Equal(large.Number("SELECT COUNT(*) FROM _coverage WHERE evidence='schema_broken'"), 0L, "Usage-only records need no UUID");
            Equal(large.Number("SELECT COUNT(*) FROM event"), 1L, "The tool call retains its event without visible text");
            Equal(large.Number("SELECT COUNT(*) FROM event WHERE raw_zstd IS NOT NULL"), 0L, "Usage-only records do not create visible messages");

            var agentDirectory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(large.Log)!, "usage-only", "subagents"));
            var agent = Path.Combine(agentDirectory.FullName, "agent-example.jsonl");
            File.WriteAllText(agent, """
                {"type":"user","sessionId":"usage-only","uuid":"agent-root","parentUuid":null,"isSidechain":true,"message":{"role":"user","content":"Read a file."}}
                """ + "\n");
            using var agentStop = new CancellationTokenSource();
            var agentWatch = ClaudeCollector.Watch(large.Store, agentStop.Token);
            try
            {
                await Until(() => large.Number("SELECT COUNT(*) FROM event WHERE raw_zstd IS NOT NULL AND uuid='agent-root' AND agent_id='example'") == 1);
                File.AppendAllText(agent, """
                    {"type":"assistant","sessionId":"usage-only","uuid":"agent-call","parentUuid":"agent-root","isSidechain":true,"message":{"id":"r3","role":"assistant","content":[{"type":"tool_use","name":"Read","id":"tool-2","input":{"file_path":"example.txt"}}]}}
                    {"type":"user","sessionId":"usage-only","uuid":"agent-result","parentUuid":"agent-call","isSidechain":true,"sourceToolAssistantUUID":"agent-call","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"tool-2","is_error":false,"content":[{"type":"text","text":"sample"}]}]}}
                    {"type":"assistant","sessionId":"usage-only","uuid":"agent-reply","parentUuid":"agent-result","isSidechain":true,"message":{"id":"r4","role":"assistant","content":[{"type":"text","text":"Read."},{"type":"thinking","thinking":"private","signature":"secret"}]}}
                    """ + "\n");
                await Until(() => large.Text("SELECT parent_uuid FROM event WHERE raw_zstd IS NOT NULL AND uuid='agent-reply'") == "agent-result");
                Equal(large.Number("""
                    SELECT COUNT(*) FROM event
                    WHERE uuid='agent-result' AND json_type(content,'$.tools[0].is_error')='false'
                        AND json_extract(content,'$.tools[0].content_length')=33 AND json_type(content,'$.tools[0].content') IS NULL
                        AND json_type(content,'$.tools[0].error_text') IS NULL
                    """), 1L, "Appended structured success retains only tool result metadata");
            }
            finally { agentStop.Cancel(); await agentWatch; }
            File.AppendAllText(large.Log, """
                {"type":"user","sessionId":"usage-only","uuid":"agent-root","message":{"content":"duplicate UUID from another file"}}
                """ + "\n");
            ClaudeCollector.Capture(large.Store);
            Equal(large.Number("SELECT count(*) FROM event WHERE uuid='agent-root'"), 1L, "Session UUID spans files");
            using (var db = new SqliteConnection($"Data Source={TranscriptSegments.Latest(large.Store, "claude")};Pooling=False"))
            {
                db.Open();
                using var raw = JsonDocument.Parse(TranscriptSegments.Raw(db, "SELECT raw_zstd FROM event WHERE uuid='agent-reply'"));
                var blocks = raw.RootElement.GetProperty("message").GetProperty("content");
                Equal(blocks.GetArrayLength(), 1, "Private thinking block removed");
                Equal(blocks[0].GetProperty("text").GetString(), "Read.", "Visible text retained");
            }
            // A tool result row can carry a trailing text block, as a fork's boilerplate does; its output must stay out of raw_zstd.
            File.AppendAllText(large.Log, """
                {"type":"user","sessionId":"usage-only","uuid":"result-with-text","parentUuid":"agent-reply","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"tool-3","is_error":false,"content":"secret output"},{"type":"text","text":"Continue."}]}}
                """ + "\n");
            ClaudeCollector.Capture(large.Store);
            Equal(large.Number("SELECT COUNT(*) FROM event WHERE uuid='result-with-text' AND block_type='tool_result' AND raw_zstd IS NULL"), 1L, "Mixed tool result row omits raw_zstd");
            Equal(large.Number("SELECT COUNT(*) FROM event WHERE json_type(content,'$.tools')='array' AND json_type(content,'$.parts') IS NULL AND raw_zstd IS NOT NULL"), 0L, "Pure tool rows omit raw payloads");

            // [thinking, text] block order, assistant isMeta, and cross-file old usage chunk replay.
            File.AppendAllText(large.Log, """
                {"type":"assistant","sessionId":"usage-only","uuid":"think-first","parentUuid":"agent-reply","message":{"id":"r5","role":"assistant","model":"m","content":[{"type":"thinking","thinking":"secret","signature":"sig"},{"type":"text","text":"After thinking."}],"usage":{"input_tokens":10,"output_tokens":1}}}
                {"type":"assistant","sessionId":"usage-only","uuid":"think-first-2","parentUuid":"think-first","message":{"id":"r5","role":"assistant","model":"m","content":[{"type":"text","text":"More."}],"usage":{"input_tokens":10,"output_tokens":2}}}
                {"type":"assistant","sessionId":"usage-only","uuid":"meta-assistant","parentUuid":"think-first-2","isMeta":true,"message":{"id":"r6","role":"assistant","content":[{"type":"text","text":"Hidden meta."}]}}
                """ + "\n");
            ClaudeCollector.Capture(large.Store);
            Equal(large.Text("SELECT json_extract(content,'$.parts[0].text') FROM event WHERE uuid='think-first'"), "After thinking.", "[thinking, text] preserves visible reply text");
            Equal(large.Number("SELECT COUNT(*) FROM event WHERE uuid='think-first' AND raw_zstd IS NOT NULL"), 1L, "[thinking, text] retains stripped raw_zstd");
            Equal(large.Number("SELECT COUNT(*) FROM event WHERE uuid='meta-assistant' AND content IS NULL AND raw_zstd IS NULL"), 1L, "assistant isMeta hides content and raw_zstd");
            File.AppendAllText(agent, """
                {"type":"assistant","sessionId":"usage-only","uuid":"think-first","parentUuid":"agent-reply","message":{"id":"r5","role":"assistant","model":"m","content":[{"type":"text","text":"After thinking."}],"usage":{"input_tokens":10,"output_tokens":1}}}
                """ + "\n");
            ClaudeCollector.Capture(large.Store);
            Equal(large.Number("SELECT output_tokens FROM usage WHERE response_id='r5' ORDER BY seq DESC LIMIT 1"), 2L, "Cross-file replay of old UUID chunk does not regress usage");

            TranscriptSegments.Validate(large.Store, "claude");
            TranscriptSegments.Validate(fixture.Store, "claude");
            Console.WriteLine("Claude incremental, replay, rollback and watch checks passed.");
        }
        finally { Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", originalHome); }
    }

    static string Title(string title) =>
        new JsonObject { ["type"] = "custom-title", ["sessionId"] = "session", ["customTitle"] = title }.ToJsonString();
    static void Equal<T>(T actual, T expected, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected)) throw new Exception($"{message}: expected {expected}, got {actual}");
    }
    static void ExpectFailure(Action operation)
    {
        try { operation(); }
        catch (Exception error) when (error is IOException or InvalidDataException or SqliteException) { return; }
        throw new Exception("Expected capture failure");
    }
    static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(30, timeout.Token);
    }

    sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "orisumi-claude-incremental-" + Guid.NewGuid());
        public string Home => Path.Combine(root, "source");
        public string Store => Path.Combine(root, "store");
        public string Log => Path.Combine(Home, "projects", "project", "session.jsonl");
        public Fixture() => Directory.CreateDirectory(Path.GetDirectoryName(Log)!);
        public long Number(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={TranscriptSegments.Latest(Store, "claude")};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand(); command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }
        public string Text(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={TranscriptSegments.Latest(Store, "claude")};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand(); command.CommandText = sql;
            return Convert.ToString(command.ExecuteScalar()) ?? "";
        }
        public void Execute(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={TranscriptSegments.Latest(Store, "claude")};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery();
        }
        public void Dispose() => DirectoryPaths.DeleteTreeWithSegments(new DirectoryInfo(root));
    }
}
