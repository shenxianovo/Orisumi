using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Orisumi.Collectors.Claude;
using Orisumi.Collectors.Codex;
using Orisumi.Core;

internal static class CaptureIntegrationChecks
{
    internal static async Task Run()
    {
        var root = Environment.CurrentDirectory;
        var host = Path.Combine(root, "Host/Cli/bin/Debug/net11.0/orisumi.dll");
        CodexChecks();
        ClaudeChecks();
        await ResidentRunChecks(host);
        Console.WriteLine("Codex and Claude capture integration checks passed.");
    }

    static void Exec(SqliteConnection db, string sql, params object?[] values)
    {
        using var command = db.CreateCommand(); command.CommandText = sql;
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"$p{i}", values[i] ?? DBNull.Value);
        command.ExecuteNonQuery();
    }
    static void Rows(SqliteConnection db, string sql, params object?[][] expected)
    {
        using var command = db.CreateCommand(); command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var index = 0;
        while (reader.Read())
        {
            Check(index < expected.Length && reader.FieldCount == expected[index].Length, $"Unexpected row shape: {sql}");
            for (var column = 0; column < reader.FieldCount; column++)
            {
                var actual = reader.IsDBNull(column) ? null : Convert.ToString(reader.GetValue(column), CultureInfo.InvariantCulture);
                var value = expected[index][column] is null ? null : Convert.ToString(expected[index][column], CultureInfo.InvariantCulture);
                Check(actual == value, $"Unexpected row {index}, column {column}: {sql}; expected {value ?? "null"}, got {actual ?? "null"}");
            }
            index++;
        }
        Check(index == expected.Length, $"Missing rows: {sql}");
    }
    static void Count(SqliteConnection db, string table, int expected) => Rows(db, $"SELECT COUNT(*) FROM {table}", [expected]);
    static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }
    // One capture round in process; the collectors read their source location from the environment.
    static void Capture(Fixture fixture, Func<string, string> capture)
    {
        Environment.SetEnvironmentVariable("CODEX_HOME", fixture.Root);
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", fixture.Root);
        try { capture(fixture.Store); }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", null);
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", null);
        }
    }
    static void CodexChecks()
    {
        const string main = "019b7a61-bc00-7111-8111-111111111111";
        const string fork = "019b7a61-bc00-7222-8222-222222222222";
        const string agent = "019b7a61-bc00-7333-8333-333333333333";
        const string segment = "019b7a61-bc00-7444-8444-444444444444";
        using var fixture = new Fixture();
        var sessions = Directory.CreateDirectory(Path.Combine(fixture.Root, "sessions/2026/01/01")).FullName;
        var archives = Directory.CreateDirectory(Path.Combine(fixture.Root, "archived_sessions")).FullName;
        var rollout = Path.Combine(sessions, $"rollout-2026-01-01T00-00-00-{main}.jsonl");
        var rows = """
            {"type":"session_meta","payload":{"id":"MAIN","session_id":"MAIN","timestamp":"2026-01-01T00:00:00Z","cwd":"/work","source":"cli","originator":"codex_cli_rs","git":{"commit_hash":"abc","branch":"main","repository_url":"https://example.test/repo"}}}
            {"type":"event_msg","payload":{"type":"task_started","turn_id":"turn","started_at":1767225600}}
            {"type":"response_item","payload":{"type":"message","role":"developer","content":[{"type":"input_text","text":"Skipped instructions"}]}}
            {"type":"turn_context","payload":{"turn_id":"turn","model":"model-a","cwd":"/work","approval_policy":"on-request","sandbox_policy":{"type":"read-only"},"effort":"high"}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"UserMessage","id":"u","content":[{"type":"text","text":"Check the file.","text_elements":[]}]},"started_at_ms":1767225600123,"completed_at_ms":1767225600124}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"CommandExecution","id":"ok","command":["cat","example.txt"],"cwd":"/work","aggregated_output":"keep out","exit_code":0,"duration":{"secs":0,"nanos":1000}}}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"CommandExecution","id":"bad","command":["cat","missing"],"cwd":"/work","aggregated_output":"file missing","exit_code":1,"duration":{"secs":1,"nanos":0}}}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"FileChange","id":"patch","changes":{"/work/example.txt":{"type":"update","unified_diff":"skip the diff","move_path":"/work/renamed.txt"},"/work/new.txt":{"type":"add","unified_diff":"skip the diff"}}}}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"McpToolCall","id":"mcp","server":"test","tool":"read","arguments":{"id":1},"status":"completed","result":{"content":[]}}}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"Reasoning","id":"r","summary_text":["skip"],"raw_content":["skip"]}}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"FutureItem","id":"future","data":"skip"}}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"Extension","kind":"web.search","id":"search","query":"example","action":{"type":"search","query":null,"queries":["example","another query"]},"results":[]}}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"AgentMessage","id":"a","content":[{"type":"text","text":"Checked."}],"phase":"final_answer"}}}
            {"type":"token_usage_record","payload":{"thread_id":"MAIN","session_id":"MAIN","turn_id":"turn","response_id":"response","usage":{"input_tokens":10,"cached_input_tokens":2,"cache_write_input_tokens":1,"output_tokens":5,"reasoning_output_tokens":2,"total_tokens":15}}}
            {"type":"event_msg","payload":{"type":"task_complete","turn_id":"turn","started_at":1767225600,"completed_at":1767225603,"last_agent_message":"Checked."}}
            {"type":"response_item","payload":{"type":"web_search_call","id":"legacy-search","status":"completed","action":{"type":"search","query":"legacy query","queries":null},"internal_chat_message_metadata_passthrough":{"turn_id":"turn"}}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"WebSearch","id":"direct-search","query":"direct query","action":{"type":"search","queries":["direct query"]}}}}
            {"type":"response_item","payload":{"type":"function_call","id":"sleep","name":"sleep","namespace":"clock","arguments":"{\"duration_ms\":1500}","call_id":"sleep","internal_chat_message_metadata_passthrough":{"turn_id":"turn"}}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"Extension","kind":"clock.sleep","id":"sleep","durationMs":1500},"started_at_ms":1767225601000,"completed_at_ms":1767225602500}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"turn","item":{"type":"Extension","kind":"image_gen.generation","id":"image","status":"completed","revisedPrompt":"A blue square","result":"AA==","transparentBackground":false,"failure":null,"savedPath":"/tmp/image.png"},"completed_at_ms":1767225602800}}
            """.Replace("MAIN", main, StringComparison.Ordinal);
        File.WriteAllText(rollout, Stamp(rows));
        File.WriteAllText(Path.Combine(sessions, $"rollout-2026-01-01T00-00-04-{main}_{fork}.jsonl"), Stamp("""
            {"type":"session_meta","payload":{"id":"FORK","session_id":"FORK","timestamp":"2026-01-01T00:00:04Z","cwd":"/work","source":"cli"}}
            {"type":"event_msg","payload":{"type":"task_started","turn_id":"fork-turn","started_at":1767225604}}
            {"type":"turn_context","payload":{"turn_id":"fork-turn","model":"model-b","cwd":"/work","approval_policy":"never","sandbox_policy":{"type":"read-only"}}}
            {"type":"event_msg","payload":{"type":"turn_aborted","turn_id":"fork-turn","reason":"interrupted","started_at":1767225604,"completed_at":1767225605}}
            """.Replace("FORK", fork, StringComparison.Ordinal)));
        File.WriteAllText(Path.Combine(archives, $"rollout-2026-01-01T00-00-04-{main}_{segment}.jsonl"), Stamp("""
            {"type":"session_meta","payload":{"id":"MAIN","session_id":"MAIN","timestamp":"2026-01-01T00:00:00Z","cwd":"/work","source":"cli"}}
            {"type":"event_msg","payload":{"type":"task_started","turn_id":"resumed-turn","started_at":1767225604}}
            {"type":"event_msg","payload":{"type":"item_completed","thread_id":"MAIN","turn_id":"resumed-turn","item":{"type":"UserMessage","id":"resumed","content":[{"type":"text","text":"Continue."}]}}}
            """.Replace("MAIN", main, StringComparison.Ordinal)));
        using (var compressor = new ZstdSharp.Compressor())
            File.WriteAllBytes(Path.Combine(archives, $"rollout-2026-01-01T00-00-05-{agent}.jsonl.zst"),
                compressor.Wrap(System.Text.Encoding.UTF8.GetBytes(Stamp("""
                    {"type":"session_meta","payload":{"id":"AGENT","session_id":"AGENT","timestamp":"2026-01-01T00:00:05Z","cwd":"/work","source":{"subagent":{"thread_spawn":{"parent_thread_id":"MAIN","depth":1}}}}}
                    {"type":"session_meta","payload":{"id":"MAIN","session_id":"MAIN","timestamp":"2026-01-01T00:00:00Z","cwd":"/work","source":"cli"}}
                    {"type":"event_msg","payload":{"type":"task_started","turn_id":"agent-turn","started_at":1767225605}}
                    {"type":"event_msg","payload":{"type":"item_completed","thread_id":"AGENT","turn_id":"agent-turn","item":{"type":"AgentMessage","id":"agent-a","content":[{"type":"text","text":"Done."}]}}}
                    """.Replace("MAIN", main, StringComparison.Ordinal).Replace("AGENT", agent, StringComparison.Ordinal)).TrimEnd())).ToArray());
        using var state = Open(Path.Combine(fixture.Root, "state_5.sqlite"));
        Exec(state, """
            CREATE TABLE threads(id TEXT PRIMARY KEY,name TEXT,title TEXT,archived INT,is_pinned INT,history_mode TEXT);
            INSERT INTO threads VALUES($p0,'A','First prompt',0,0,'legacy');
            INSERT INTO threads VALUES('state-only','Ignored','ignored',0,0,'paginated');
            """, main);
        File.WriteAllText(Path.Combine(fixture.Root, "thread_history_1.sqlite"), "not a database");
        Capture(fixture, CodexCollector.Capture);
        using var db = Open(fixture.Database("codex"));
        Capture(fixture, CodexCollector.Capture);
        Exec(state, "UPDATE threads SET name='B',archived=1 WHERE id=$p0", main);
        Capture(fixture, CodexCollector.Capture);
        Exec(state, "UPDATE threads SET name=NULL,is_pinned=1 WHERE id=$p0", main);
        Capture(fixture, CodexCollector.Capture);
        Rows(db, "SELECT name,archived,pinned FROM thread WHERE via='poll' ORDER BY seq",
            ["A", 0, 0], ["B", 1, null], ["", null, 1]);
        Rows(db, "SELECT key,created_at,cwd,git_branch,git_sha,git_origin_url FROM thread WHERE git_sha IS NOT NULL",
            [main, 1767225600000L, "/work", "main", "abc", "https://example.test/repo"]);
        Rows(db, "SELECT key,parent_thread FROM thread WHERE parent_thread IS NOT NULL ORDER BY key", [main, ""], [fork, main], [agent, main]);
        Rows(db, "SELECT key, status, started_at, ended_at FROM turn WHERE status IS NOT NULL ORDER BY key,seq",
            [main + "/resumed-turn", "started", 1767225604000L, null],
            [main + "/turn", "started", 1767225600000L, null], [main + "/turn", "completed", null, 1767225603000L],
            [fork + "/fork-turn", "started", 1767225604000L, null], [fork + "/fork-turn", "aborted", null, 1767225605000L],
            [agent + "/agent-turn", "started", 1767225605000L, null]);
        var rolloutName = Path.GetFileNameWithoutExtension(rollout);
        Rows(db, "SELECT item_type,json_extract(content,'$.parts[0].text'),started_at,completed_at,src FROM item WHERE turn_id='turn' AND raw_zstd IS NOT NULL ORDER BY seq",
            ["UserMessage", "Check the file.", 1767225600123L, 1767225600124L, rolloutName + ":5"],
            ["AgentMessage", "Checked.", null, null, rolloutName + ":13"]);
        Rows(db, "SELECT count(*) FROM item WHERE raw_zstd IS NOT NULL AND turn_id='resumed-turn'", [1]);
        Rows(db, "SELECT turn_id,json_extract(content,'$.reason') FROM item WHERE kind='turn_aborted'", ["fork-turn", "interrupted"]);
        Rows(db, "SELECT thread,json_extract(content,'$.parts[0].text') FROM item WHERE item_id='agent-a'", [agent, "Done."]);
        Rows(db, """
            SELECT item_id,json_extract(content,'$.output_length'),json_extract(content,'$.aggregated_output'),
                json_extract(content,'$.duration.secs') FROM item
            WHERE item_type='CommandExecution' ORDER BY seq
            """, ["ok", 8, null, 0], ["bad", 12, "file missing", 1]);
        Rows(db, """
            SELECT item_id,json_extract(content,'$.changes."/work/example.txt".type'),
                json_extract(content,'$.changes."/work/example.txt".move_path'),
                json_extract(content,'$.changes."/work/example.txt".unified_diff')
            FROM item WHERE item_type='FileChange'
            """, ["patch", "update", "/work/renamed.txt", null]);
        Rows(db, """
            SELECT json_extract(content,'$.server'),json_extract(content,'$.tool'),json_extract(content,'$.arguments.id'),
                json_extract(content,'$.status'),json_extract(content,'$.result')
            FROM item WHERE item_type='McpToolCall'
            """, ["test", "read", 1, "completed", null]);
        Rows(db, """
            SELECT kind,turn_id,json_extract(content,'$.query'),json_extract(content,'$.queries[1]'),
                json_extract(content,'$.status'),json_extract(content,'$.results')
            FROM item WHERE item_type='WebSearch' ORDER BY seq
            """, ["item_completed", "turn", "example", "another query", "completed", null],
            ["web_search_call", "turn", "legacy query", null, "completed", null],
            ["item_completed", "turn", "direct query", null, "completed", null]);
        Rows(db, """
            SELECT kind,item_type,started_at,completed_at,json_extract(content,'$.duration_ms')
            FROM item WHERE item_id='sleep'
            """, ["item_completed", "Sleep", 1767225601000L, 1767225602500L, 1500]);
        Rows(db, """
            SELECT item_type,json_extract(content,'$.revised_prompt'),json_extract(content,'$.status'),
                json_extract(content,'$.result'),json_extract(content,'$.savedPath')
            FROM item WHERE item_id='image'
            """, ["ImageGeneration", "A blue square", "completed", null, null]);
        Rows(db, """
            SELECT item_type,content FROM item
            WHERE item_id IN ('r','future') ORDER BY seq
            """, ["Reasoning", null], ["FutureItem", null]);
        Rows(db, """
            SELECT json_extract(content,'$.model'),json_extract(content,'$.approval_policy'),json_extract(content,'$.sandbox_policy.type'),
                json_extract(content,'$.effort') FROM item
            WHERE turn_id='turn' AND kind='turn_context'
            """, ["model-a", "on-request", "read-only", null]);
        Rows(db, """
            SELECT model,input_tokens,cache_read_tokens,cache_write_tokens,output_tokens,reasoning_tokens,total_tokens
            FROM usage
            """, ["model-a", 10, 2, 1, 5, 2, 15]);
        Count(db, "item", 23);
        Rows(db, "SELECT stop_reason,error,confirmed_until_at IS NOT NULL FROM _runs GROUP BY stop_reason", ["completed", null, 1]);
        Exec(state, "DELETE FROM threads WHERE id=$p0", main);
        Capture(fixture, CodexCollector.Capture);
        Rows(db, "SELECT unknown FROM thread WHERE unknown IS NOT NULL", ["archived,name,pinned"]);
        Rows(db, "SELECT count(DISTINCT key) FROM thread", [3]);
        Rows(db, """
            SELECT event_time_min, event_time_max=(SELECT max(end_at) FROM _coverage WHERE mode='drift'),
                (SELECT max(ended_at) FROM turn) FROM _segment
            """, [1767225600000L, 1, 1767225605000L]);
        TranscriptSegments.Validate(fixture.Store, "codex");
        Count(db, "item", 23);
        Console.WriteLine("PASS: Codex rollout events, lineage, content, response usage and independent metadata changes");

        static string Stamp(string rows) => string.Join("\n", rows.Split('\n').Select((line, ordinal) =>
            "{\"timestamp\":\"2026-01-01T00:00:00Z\",\"ordinal\":" + ordinal + "," + line[1..])) + "\n";
    }

    static void ClaudeChecks()
    {
        using var fixture = new Fixture();
        var directory = Directory.CreateDirectory(Path.Combine(fixture.Root, "projects/test"));
        File.WriteAllText(Path.Combine(directory.FullName, "s.jsonl"), """
            {"type":"user","sessionId":"s","uuid":"u","parentUuid":null,"isSidechain":false,"cwd":"/work","gitBranch":"main","entrypoint":"cli","origin":{"kind":"human"},"promptSource":"repl","permissionMode":"default","message":{"role":"user","content":"Read the example."}}
            {"type":"custom-title","sessionId":"s","customTitle":"A"}
            {"type":"assistant","sessionId":"s","uuid":"thinking","parentUuid":"u","timestamp":"2026-01-01T00:00:00Z","message":{"id":"r","role":"assistant","model":"model","content":[{"type":"thinking","thinking":"private","signature":"example"}],"usage":{"input_tokens":10,"output_tokens":1}}}
            {"type":"assistant","sessionId":"s","uuid":"a","parentUuid":"thinking","timestamp":"2026-01-01T00:00:00Z","message":{"id":"r","role":"assistant","model":"model","content":[{"type":"text","text":"Checking."}],"usage":{"input_tokens":10,"output_tokens":2}}}
            {"type":"assistant","sessionId":"s","uuid":"call","parentUuid":"a","message":{"id":"r","role":"assistant","model":"model","content":[{"type":"tool_use","id":"tool-1","name":"Read","input":{"file_path":"example.txt","range":{"first":1}},"caller":{"type":"direct"}}],"usage":{"input_tokens":10,"output_tokens":2}}}
            {"type":"attachment","sessionId":"s","uuid":"attachment","parentUuid":"call","attachment":{"type":"hook_success","content":"private"}}
            {"type":"user","sessionId":"s","uuid":"result","parentUuid":"call","sourceToolAssistantUUID":"call","permissionDecision":{"decision":"allow","source":"rule","reasonType":"example"},"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"tool-1","content":"success output"}]}}
            {"type":"assistant","sessionId":"s","uuid":"error-call","parentUuid":"result","message":{"id":"r2","role":"assistant","content":[{"type":"tool_use","id":"tool-2","name":"Read","input":{"file_path":"missing.txt"}}]}}
            {"type":"user","sessionId":"s","uuid":"error","parentUuid":"error-call","sourceToolAssistantUUID":"error-call","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"tool-2","is_error":true,"content":"Missing.\nTry another file."}]}}
            {"type":"assistant","sessionId":"s","uuid":"done","parentUuid":"error","message":{"id":"r3","role":"assistant","content":[{"type":"text","text":"Done."}]}}
            {"type":"system","subtype":"turn_duration","sessionId":"s","uuid":"system","parentUuid":"done","isMeta":true,"durationMs":100}
            {"type":"user","sessionId":"s","uuid":"slash","parentUuid":"system","message":{"role":"user","content":"<command-name>/status</command-name>"}}
            {"type":"user","sessionId":"s","uuid":"branch","parentUuid":"system","message":{"role":"user","content":[{"type":"image","source":{"type":"base64","media_type":"image/png","data":"AA=="},"extra":"omit"}]}}
            {"type":"assistant","sessionId":"s","uuid":"side","parentUuid":"slash","isSidechain":true,"agentId":"side-agent","message":{"role":"assistant","content":[{"type":"text","text":"Side task."}]}}
            {"type":"user","sessionId":"s","uuid":"meta","parentUuid":"branch","isMeta":true,"message":{"role":"user","content":"hidden"}}
            {"type":"future-event","sessionId":"s","uuid":"unknown","payload":"private"}
            {"type":"assistant","sessionId":"s","uuid":"future-block","parentUuid":"meta","message":{"role":"assistant","content":[{"type":"future","body":"private"}]}}
            {"type":"user","sessionId":"s","uuid":"document","parentUuid":"future-block","message":{"role":"user","content":[{"type":"document","title":"Example","source":{"type":"text","media_type":"text/plain","data":"sample"}}]}}
            {"type":"ai-title","sessionId":"s","aiTitle":"A"}
            {"type":"custom-title","sessionId":"s","customTitle":"A"}
            {"type":"ai-title","sessionId":"s","aiTitle":"Suggestion"}
            {"type":"ai-title","sessionId":"s","aiTitle":"Suggestion"}
            {"type":"custom-title","sessionId":"s","customTitle":"B"}
            {"type":"custom-title","sessionId":"s","customTitle":"A"}
            {"type":"file-history-snapshot","messageId":"u"}
            {"type":"api-request","sessionId":"s"}
            {"type":"queue-operation","sessionId":"s"}
            {"type":"agent-name","sessionId":"s"}
            {"type":"permission-mode","sessionId":"s"}
            """ + "\n");
        var subagents = Directory.CreateDirectory(Path.Combine(directory.FullName, "s", "subagents"));
        File.WriteAllText(Path.Combine(subagents.FullName, "agent-example.jsonl"), """
            {"type":"user","sessionId":"child","uuid":"child-root","parentUuid":null,"isSidechain":true,"agentId":"example","message":{"role":"user","content":"Child task."}}
            """ + "\n");

        Capture(fixture, ClaudeCollector.Capture);
        using var db = Open(fixture.Database("claude"));
        Capture(fixture, ClaudeCollector.Capture);
        Rows(db, "SELECT CASE WHEN ai_title IS NULL THEN 'custom' ELSE 'ai' END, coalesce(custom_title,ai_title) FROM session WHERE coalesce(custom_title,ai_title) IS NOT NULL ORDER BY seq",
            ["custom", "A"], ["ai", "A"], ["ai", "Suggestion"], ["custom", "B"], ["custom", "A"]);
        Rows(db, "SELECT key,parent_session FROM session WHERE parent_session IS NOT NULL ORDER BY key",
            ["child", "s"], ["s", ""]);
        Rows(db, """
            SELECT uuid,parent_uuid,block_type,created_at,response_id,cwd,git_branch,entrypoint,prompt_source,permission_mode
            FROM event WHERE uuid IN ('u','thinking','slash','unknown') ORDER BY uuid
            """,
            ["slash", "system", "text", null, null, null, null, null, null, null],
            ["thinking", "u", "thinking", 1767225600000L, "r", null, null, null, null, null],
            ["u", "", "text", null, null, "/work", "main", "cli", "repl", "default"],
            ["unknown", null, null, null, null, null, null, null, null, null]);
        Rows(db, """
            SELECT uuid,parent_uuid,row_type,block_type,is_sidechain,agent_id
            FROM event WHERE uuid IN ('attachment','system','side','child-root') ORDER BY uuid
            """, ["attachment", "call", "attachment", "hook_success", 0, null], ["child-root", "", "user", "text", 1, "example"],
            ["side", "slash", "assistant", "text", 1, "side-agent"], ["system", "done", "system", "turn_duration", 0, null]);
        Rows(db, """
            SELECT uuid,parent_uuid,json_extract(content,'$.parts[0].text') FROM event WHERE session='s' AND raw_zstd IS NOT NULL ORDER BY seq
            """, ["u", "", "Read the example."], ["a", "thinking", "Checking."], ["done", "error", "Done."],
            ["slash", "system", "<command-name>/status</command-name>"], ["branch", "system", null],
            ["side", "slash", "Side task."], ["document", "future-block", null]);
        Rows(db, """
            SELECT uuid,json_extract(content,'$.source.data'),json_type(content,'$.extra'),json_extract(content,'$.parts[0].title')
            FROM event WHERE block_type IN ('image','document') ORDER BY uuid
            """, ["branch", null, null, null], ["document", null, null, "Example"]);
        Check(TranscriptSegments.Raw(db, "SELECT raw_zstd FROM event WHERE uuid='branch'").Contains("AA==") &&
            TranscriptSegments.Raw(db, "SELECT raw_zstd FROM event WHERE uuid='document'").Contains("sample"),
            "Media bytes must still be recoverable from the original line");
        Rows(db, """
            SELECT call.uuid,result.uuid,json_extract(call.content,'$.tools[0].name'),json_extract(call.content,'$.tools[0].input.range.first'),
                   json_type(result.content,'$.tools[0].is_error'),json_extract(result.content,'$.tools[0].content_length'),
                   json_extract(result.content,'$.tools[0].permission_decision'),json_extract(result.content,'$.tools[0].permission_source'),
                   json_type(result.content,'$.tools[0].content'),json_extract(result.content,'$.tools[0].error_text')
            FROM event call JOIN event result USING(session,tool_use_id)
            WHERE call.block_type='tool_use' AND result.block_type='tool_result' ORDER BY call.uuid
            """, ["call", "result", "Read", 1, "null", 14, "allow", "rule", null, null],
            ["error-call", "error", "Read", null, "true", 26, null, null, null, "Missing.\nTry another file."]);
        Rows(db, """
            SELECT e.uuid FROM event e WHERE e.content IS NULL ORDER BY e.uuid
            """, ["attachment"], ["future-block"], ["meta"], ["system"], ["thinking"], ["unknown"]);
        Rows(db, """
            SELECT COUNT(*) FROM event e WHERE e.parent_uuid != ''
              AND NOT EXISTS (SELECT 1 FROM event p WHERE (p.session,p.uuid)=(e.session,e.parent_uuid))
            """, [0]);
        Rows(db, "SELECT output_tokens FROM usage ORDER BY seq", [1], [2]);
        Rows(db, "SELECT response_id,input_tokens,output_tokens FROM usage ORDER BY seq DESC LIMIT 1", ["r", 10, 2]);
        TranscriptSegments.Validate(fixture.Store, "claude");
        Rows(db, """
            SELECT event_time_min, event_time_max=(SELECT max(end_at) FROM _coverage WHERE mode='drift'),
                (SELECT max(created_at) FROM event) FROM _segment
            """, [1767225600000L, 1, 1767225600000L]);
        Rows(db, "PRAGMA foreign_key_check");
        Rows(db, "SELECT stop_reason,error FROM _runs GROUP BY stop_reason", ["completed", null]);
        Console.WriteLine("PASS: Claude event chains, selected content, titles and response usage");
    }

    static async Task ResidentRunChecks(string host)
    {
        using var fixture = new Fixture();
        var directory = Directory.CreateDirectory(Path.Combine(fixture.Root, "projects/test"));
        File.WriteAllText(Path.Combine(directory.FullName, "session.jsonl"), """
            {"type":"user","sessionId":"019b7a61-bc00-7111-8111-111111111111","uuid":"019b7a61-bc00-7111-8111-222222222222","parentUuid":null,"message":{"role":"user","content":"hi"}}
            """ + "\n");
        Instance.Create(fixture.Store, "test_claude");
        var identity = (await ProgramDescription.Read(RunProcess.Dotnet, [host], default)).Identity;
        var arguments = new[] { "--store", fixture.Store, "claude", "capture" };
        for (var run = 1; run <= (OperatingSystem.IsWindows() ? 1 : 2); run++)
        {
            using var process = Start(RunProcess.Dotnet, [host, .. arguments], fixture);
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var status = await process.StandardOutput.ReadLineAsync(timeout.Token);
                if (status?.StartsWith("Claude Code: ", StringComparison.Ordinal) != true)
                    throw new Exception(status ?? await error.WaitAsync(timeout.Token));
                using var db = Open(fixture.Database("claude"));
                Rows(db, "SELECT run,confirmed_until_at IS NOT NULL FROM _runs WHERE run=(SELECT MAX(run) FROM _runs) AND stopped_at IS NULL", [run, 1]);
                Rows(db, "SELECT collector_identity FROM _runs WHERE run=(SELECT MAX(run) FROM _runs)",
                    [identity]);
                if (run == 1) process.Kill();
                else if (!OperatingSystem.IsWindows()) process.Signal(PosixSignal.SIGTERM);
                await process.WaitForExitAsync(timeout.Token);
                // Windows signals a killed process before its file objects are cleaned up (seen 1.7 ms later in ETW),
                // so the next writer starts only once the killed writer's lock can be opened exclusively.
                if (run == 1) await Released(new Store(fixture.Store).LockFile("facts.claude.writer"));
                if (run == 2)
                {
                    var diagnostics = await error;
                    Check(process.ExitCode == 0 && !diagnostics.Contains("Unhandled exception"), diagnostics);
                }
                Rows(db, "SELECT run,stop_reason,stopped_at IS NOT NULL,confirmed_until_at IS NOT NULL FROM _runs ORDER BY run",
                    run == 1 ? [[1, null, 0, 1]] : [[1, null, 0, 1], [2, "completed", 1, 1]]);
                Count(db, "event", 1);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            }
        }
        if (OperatingSystem.IsWindows())
        {
            var previous = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", fixture.Root);
            try
            {
                using var stop = new CancellationTokenSource();
                var watch = ClaudeCollector.Watch(fixture.Store, stop.Token);
                stop.Cancel();
                await watch;
                using var db = Open(fixture.Database("claude"));
                Rows(db, "SELECT run,stop_reason,stopped_at IS NOT NULL FROM _runs ORDER BY run",
                    [1, null, 0], [2, "completed", 1]);
            }
            finally { Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previous); }
        }
        Console.WriteLine("PASS: a killed run remains unconfirmed and graceful shutdown records completed");
    }

    static async Task Released(string path)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (IOException error) when ((error.HResult & 0xffff) == 32 && deadline.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(10);
            }
        }
    }

    static Process Start(string executable, string[] arguments, Fixture? fixture = null)
    {
        var start = new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        if (fixture is not null)
        {
            // Point the source readers at fixtures in the child only; never import personal data.
            start.Environment["CODEX_HOME"] = fixture.Root;
            start.Environment["CLAUDE_CONFIG_DIR"] = fixture.Root;
        }
        return Process.Start(start) ?? throw new Exception($"Cannot start {executable}");
    }

    sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("orisumi-facts-");
        internal string Root => directory.FullName;
        internal string Store => Path.Combine(Root, "store");
        internal string Database(string source) => TranscriptSegments.Latest(Store, source)!;
        public void Dispose() => directory.Delete(recursive: true);
    }
}
