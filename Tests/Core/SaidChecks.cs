using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Query;
using ZstdSharp;

internal static class SaidChecks
{
    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-said-");
        try
        {
            var store = new Store(temp.FullName);
            var midnight = DateTimeOffset.Parse("2026-07-01T00:00:00+09:00").ToUnixTimeMilliseconds();
            var now = midnight - 100;
            SegmentStreamWriter Writer(StreamSchema schema) => new(store.Root, schema, "fixture", clockUtcMs: () => now);
            long Set(SegmentRound r, string kind, string key, params (string, object?)[] fields) =>
                r.WriteState(kind, key, "set", now, null, Fields(fields));
            using var compressor = new Compressor();
            byte[] Raw(string json) => compressor.Wrap(System.Text.Encoding.UTF8.GetBytes(json)).ToArray();
            var raw = Raw("""{"original":"hello","message":{"content":[{"type":"text","text":"first"},{"type":"image"},{"type":"document"}]}}""");
            long Block(SegmentRound r, string uuid, string role, string type, string? via, string? content,
                int side = 0, string session = "claude-root", byte[]? line = null, string entrypoint = "cli") => r.WriteEvent("event", now, Fields(
                    ("session", session), ("uuid", uuid), ("created_at", now), ("row_type", role), ("block_type", type), ("prompt_source", via),
                    ("is_sidechain", side), ("content", content), ("raw_zstd", line), ("cwd", "/claude"), ("entrypoint", entrypoint)));
            // A sealed segment keeps the columns it was written with; readers meet it after the declaration has grown.
            var older = ClaudeSchema.Schema with
            {
                Kinds = [.. ClaudeSchema.Schema.Kinds.Where(k => k.Name != "pull_request").Select(k => k.Name switch
                {
                    "session" => k with { Fields = [.. k.Fields.Where(f => f.Name is "parent_session" or "ai_title")] },
                    "event" => k with { Fields = [.. k.Fields.Where(f => f.Name != "entrypoint")] },
                    _ => k
                })]
            };
            using (var claude = Writer(older))
            {
                claude.Run(r =>
                {
                    Set(r, "session", "older-segment", ("ai_title", "Before the new columns"));
                    return r.WriteEvent("event", now - 86_400_000, Fields(("session", "older-segment"), ("uuid", "older"), ("created_at", now - 86_400_000),
                        ("row_type", "user"), ("block_type", "text"), ("prompt_source", "typed"), ("is_sidechain", 0), ("content", """{"parts":[{"type":"text","text":"before"}]}""")));
                });
                string[] paths = [.. FactStream.Read(store, "claude").Single(s => s.Id == claude.StreamId).Paths];
                Check(SegmentRows.Read(paths, "SELECT url FROM pull_request").Count() == 0 &&
                    SegmentRows.Read(paths, "SELECT entrypoint FROM event").Select(r => r.IsDBNull(0)).Single(), "a table or column a segment predates reads as empty or NULL");
            }
            var copies = new List<string>();
            for (var i = 0; i < 2; i++)
            {
                if (i == 1) File.Delete(store.SegmentPointerFile("facts", "claude"));
                using var claude = Writer(ClaudeSchema.Schema);
                claude.Run(r =>
                {
                    Set(r, "session", "claude-root", ("custom_title", ""), ("ai_title", "Claude thread"));
                    Set(r, "session", "claude-child", ("parent_session", "claude-root"));
                    // An Agent that moved into a subfolder is still the same conversation.
                    r.WriteEvent("event", now, Fields(("session", "claude-root"), ("uuid", "moved"), ("created_at", now + 1), ("row_type", "assistant"),
                        ("block_type", "thinking"), ("is_sidechain", 0), ("cwd", "/claude/sub")));
                    var seq = Block(r, "question", "user", "text", "typed", """{"parts":[{"type":"text","text":"first"},{"type":"image"},{"type":"document"}]}""", line: raw);
                    copies.Add($"claude/{claude.StreamId}/{seq}");
                    // Logs without promptSource.
                    Block(r, "legacy", "user", "text", null, """{"parts":[{"type":"text","text":"typed long ago"}]}""");
                    Block(r, "command", "user", "text", null, """{"parts":[{"type":"text","text":"<command-name>/model</command-name>"}]}""");
                    Block(r, "interrupt", "user", "text", null, """{"parts":[{"type":"text","text":"[Request interrupted by user]"}]}""");
                    Block(r, "pasted", "user", "text", null, """{"parts":[{"type":"text","text":"<html></html>\ncan it sort by date"}]}""");
                    Block(r, "notice", "user", "text", null, """{"parts":[{"type":"text","text":"[Inbox notice]"}]}""", entrypoint: "sdk-cli");
                    Block(r, "task", "user", "text", "sdk", """{"parts":[{"type":"text","text":"dispatched task"}]}""", session: "claude-exec", entrypoint: "sdk-cli");
                    Block(r, "brief", "user", "text", "sdk", """{"parts":[{"type":"text","text":"brief from another session"}],"not_typed":true}""", session: "claude-brief", entrypoint: "claude-desktop");
                    Block(r, "picture", "user", "image", "sdk", """{"parts":[{"type":"image"}],"not_typed":true}""", session: "claude-brief", entrypoint: "claude-desktop");
                    Block(r, "result", "assistant", "text", null, """{"parts":[{"type":"text","text":"dispatched answer"}]}""", session: "claude-exec", entrypoint: "sdk-cli");
                    Block(r, "blank", "assistant", "text", null, """{"parts":[{"type":"text","text":"\n"}]}""");
                    // The typed block after an IDE notice is only in the second stream's copy.
                    Block(r, "ide", "user", "text", "sdk", i == 0 ? """{"parts":[{"type":"text","text":"<ide_opened_file>x</ide_opened_file>"}]}"""
                        : """{"parts":[{"type":"text","text":"<ide_opened_file>x</ide_opened_file>"},{"type":"text","text":"real words"}]}""");
                    Block(r, "reply", "assistant", "text", null, """{"parts":[{"type":"text","text":"answer"}]}""");
                    Block(r, "limit", "user", "text", null, """{"usage_limit_note":"wrap_up"}""", 1, "claude-child");
                    return Block(r, "side", "user", "text", null, """{"parts":[{"type":"text","text":"side"}]}""", 1, "claude-child");
                });
            }

            const string user = """{"parts":[{"type":"text","text":"hello"},{"type":"image","ref":"x"}]}""";
            long Item(SegmentRound r, string id, string thread, string type, long at, string content) =>
                r.WriteEvent("item", now, Fields(("thread", thread), ("item_type", type), ("kind", "item_completed"),
                    ("item_id", id), ("recorded_at", at - 50), ("completed_at", at), ("content", content)));
            string codexRef = "";
            using (var cx = Writer(CodexSchema.Schema))
                cx.Run(r =>
                {
                    Set(r, "thread", "root", ("name", "Root"), ("cwd", "/root"), ("source", "vscode"));
                    Set(r, "thread", "child", ("parent_thread", "root"), ("source", """{"subagent":{}}"""));
                    Set(r, "thread", "exec", ("source", "exec"));
                    Set(r, "thread", "guardian", ("source", """{"subagent":{"other":"guardian"}}"""));
                    Item(r, "review", "guardian", "UserMessage", midnight + 1, TranscriptSegments.TextPart("review this"));
                    Item(r, "voice", "root", "UserMessage", midnight + 7, """{"parts":[{"type":"text","text":"<realtime_delegation>\n  <input>keep going</input>\n  <transcript_delta>user: <source>transcript_tail_flush</source>\nuser: keep going</transcript_delta>\n</realtime_delegation>"}]}""");
                    Item(r, "browser", "root", "UserMessage", midnight + 8, """{"parts":[{"type":"text","text":"\n# Files mentioned by the user:\n\n## notes.txt: /tmp/notes.txt\n<in-app-browser-context source=\"ambient-ui-state\">\n- Current URL: x\n</in-app-browser-context>\n\n## My request:\nfix the width"}]}""");
                    Item(r, "flush", "root", "UserMessage", midnight + 10, """{"parts":[{"type":"text","text":"  <realtime_delegation>\n  <source>transcript_tail_flush</source>\n  <input>The user just ended their realtime session...</input>\n</realtime_delegation>"}]}""");
                    r.WriteEvent("item", now, Fields(("thread", "root"), ("kind", "realtime_item"), ("item_type", "transcript_segment"),
                        ("item_id", "segment"), ("recorded_at", midnight + 11), ("content", """{"realtime_session_id":"s","role":"user","text":"voice transcript"}""")));
                    Item(r, "wake", "root", "UserMessage", midnight + 9, """{"parts":[{"type":"text","text":"<heartbeat>\n  <instructions>keep working</instructions>\n</heartbeat>"}]}""");
                    Item(r, "center", "child", "UserMessage", midnight + 6, user);
                    Item(r, "before", "root", "UserMessage", midnight - 1, TranscriptSegments.TextPart("before"));
                    Item(r, "reply", "root", "AgentMessage", midnight, """{"parts":[{"type":"text","text":"reply"}]}""");
                    Item(r, "delegated", "exec", "UserMessage", midnight + 1, user);
                    Item(r, "task", "child", "UserMessage", midnight + 2, user);
                    var seq = Item(r, "center", "root", "UserMessage", midnight + 3, user);
                    codexRef = $"codex/{cx.StreamId}/{seq}";
                    Item(r, "after", "root", "UserMessage", midnight + 4, TranscriptSegments.TextPart("after"));
                    return Item(r, "tail", "root", "UserMessage", midnight + 5, TranscriptSegments.TextPart("tail"));
                });
            File.Delete(store.SegmentPointerFile("facts", "codex"));
            using (var replay = Writer(CodexSchema.Schema))
                replay.Run(r => Item(r, "center", "root", "UserMessage", midnight + 3, user));

            string agRef = "", revisionRef = "";
            using (var ag = Writer(AntigravitySchema.Schema))
            {
                ag.Run(r =>
                {
                    Set(r, "conversation", "ag", ("title", "AG"), ("workspace_uris", """["file:///tmp/ag"]"""));
                    Set(r, "conversation", "ag-child", ("parent_conversation", "ag"));
                    Set(r, "step", "ag-child/0", ("step_type", "USER_INPUT"), ("content", "child step"));
                    Set(r, "step", "ag/1", ("step_type", "PLANNER_RESPONSE"), ("content", "planner"));
                    Set(r, "step", "ag/2", ("step_type", "PLANNER_RESPONSE"), ("content", "withdrawn"));
                    r.WriteState("step", "ag/2", "set", now, null, null, unknownFields: ["content"]);
                    var seq = Set(r, "step", "ag/0", ("step_type", "USER_INPUT"), ("source", "USER_EXPLICIT"),
                        ("created_at", midnight - 10), ("content", "draft"));
                    agRef = $"antigravity/{ag.StreamId}/{seq}";
                    return seq;
                });
                now += 3 * 86_400_000L;
                ag.Run(r =>
                {
                    Set(r, "step", "ag/1", ("status", "DONE"));
                    var seq = Set(r, "step", "ag/0", ("content", "prefix<USER_REQUEST>  revised\n </USER_REQUEST>suffix"));
                    revisionRef = $"antigravity/{ag.StreamId}/{seq}";
                    return seq;
                });
            }
            string macRef, channelRef = "", coverageRef = "";
            using (var mac = Writer(DesktopSchema.For("macos")))
            {
                mac.Run(r =>
                {
                    channelRef = $"macos/{mac.StreamId}/{r.WriteChannel(now, "applications", 1, reason: "snapshot_received")}";
                    coverageRef = $"macos/{mac.StreamId}/{r.WriteCoverage("accessibility", "permission", now, now, "snapshot_denied")}";
                    return Set(r, "process", "p", ("app_name", "A"), ("app_id", "app"));
                });
                var seq = mac.Run(r => Set(r, "process", "p", ("app_name", "B")));
                macRef = $"macos/{mac.StreamId}/{seq}";
            }

            string[] dates = ["--from", "2026-06-30", "--to", "2026-07-01", "--time-zone", "Asia/Tokyo"];
            var all = await Run(0, ["said", .. dates]);
            Check(all.Where(r => Str(r, "source") != "claude").Select(r => Str(r, "text"))
                .SequenceEqual(["revised", "before", "hello\n[image]", "after", "tail", "keep going", "fix the width"]),
                "chronology, folded step text, Codex dedup, Desktop wrappers and default exclusions");
            var claudeTexts = all.Where(r => Str(r, "source") == "claude").Select(r => (Str(r, "text"), Str(r, "via"))).ToArray();
            Check(claudeTexts.Length == 4 && claudeTexts.ToHashSet().SetEquals([("first\n[image]\n[document]", "typed"), ("typed long ago", null),
                ("<html></html>\ncan it sort by date", null), ("<ide_opened_file>x</ide_opened_file>\nreal words", "sdk")]),
                "Claude legacy prompts, ordered parts, replay dedup and exclusions");
            var c = all.First(r => Str(r, "text") == "first\n[image]\n[document]");
            Check(copies.Contains(Str(c, "ref")!) && Str(c, "title") == "Claude thread" && Str(c, "cwd") == "/claude" && Str(c, "via") == "typed",
                "Claude replay ref and day metadata");
            var step = all.Single(r => Str(r, "source") == "antigravity");
            Check(Str(step, "ref") == agRef && Str(step, "at") == "2026-06-30T23:59:59.99+09:00" && Str(step, "cwd") == "/tmp/ag",
                "Antigravity revision keeps first seq and created_at");
            var next = await Run(0, "said", "--from", "2026-07-01", "--to", "2026-07-01", "--time-zone", "Asia/Tokyo");
            Check(next.Length == 5 && next.All(r => Str(r, "at")!.StartsWith("2026-07-01")), "inclusive local dates across midnight");
            var exact = await Run(0, "said", "--from", "2026-06-30T15:00:00.003Z", "--to", "2026-07-01T00:00:00.004+09:00",
                "--time-zone", "Asia/Tokyo");
            var host = HostIdentity.Read();
            var key = new Orisumi.Capture.Storage.DatabaseHost(host.Platform, host.HardwareUuid, host.MachineGuid).DeviceKey(null);
            Check(exact.Length == 1 && Str(exact[0], "at") == "2026-07-01T00:00:00.003+09:00" &&
                Str(exact[0], "text") == "hello\n[image]", "exact half-open interval");
            Check(Str(exact[0], "device") == key && Str(exact[0], "device_name") == host.HostName, "device key and host name");
            var withAgents = await Run(0, ["said", .. dates, "--agents"]);
            Check(withAgents.Where(r => Str(r, "via")?.StartsWith("agent:") == true).Select(r => (Str(r, "session"), Str(r, "via"))).ToHashSet()
                .SetEquals([("claude-root", "agent:sidechain"), ("claude-exec", "agent:exec"), ("claude-brief", "agent:exec"), ("root", "agent:subagent"), ("exec", "agent:exec"), ("guardian", "agent:subagent"), ("root", "agent:automation"),
                    ("ag", "agent:subagent")]), "agent origins");
            Check(Str(withAgents.Single(m => Str(m, "text") == "The user just ended their realtime session..."), "via") == "agent:automation",
                "Realtime session close is an automated handoff");
            Check(withAgents.Where(r => Str(r, "via") == "agent:sidechain").Select(r => Str(r, "text")).SequenceEqual(["side"]), "hidden notices are not agent input");
            Check(withAgents.Count(r => Str(r, "session") == "root" && Str(r, "via") == "agent:subagent") == 1, "child copies of parent messages are not new input");
            var withReplies = await Run(0, ["said", .. dates, "--replies"]);
            var replies = withReplies.Where(r => Str(r, "role") == "assistant").ToArray();
            Check(replies.Select(r => Str(r, "text")).Order().SequenceEqual(["answer", "planner", "reply"]) && replies.All(r => Str(r, "via") == null),
                "visible replies from all three sources");
            var command = new JsonObject { ["command"] = new JsonArray("sh", "-c", new string('x', 210) + "派活"), ["exit_code"] = 0 }.ToJsonString();
            string commandRef = "";
            using (var cx = Writer(CodexSchema.Schema))
                cx.Run(r =>
                {
                    var seq = r.WriteEvent("item", now, Fields(("thread", "exec"), ("item_type", "CommandExecution"),
                        ("item_id", "tool"), ("kind", "item_completed"), ("started_at", midnight), ("completed_at", midnight + 6), ("content", command)));
                    commandRef = $"codex/{cx.StreamId}/{seq}";
                    const string search = """{"query":"original","queries":["expanded"]}""";
                    Item(r, "search", "exec", "WebSearch", midnight + 57, search);
                    r.WriteEvent("item", now, Fields(("thread", "exec"), ("item_type", "WebSearch"), ("item_id", "search"),
                        ("kind", "web_search_call"), ("recorded_at", midnight + 8), ("content", search)));
                    Item(r, "image", "exec", "ImageGeneration", midnight + 59, """{"revised_prompt":"red umbrella"}""");
                    return Item(r, "nested", "child", "ImageView", midnight + 60, "{}");
                });
            using (var claude = Writer(ClaudeSchema.Schema))
                claude.Run(r =>
                {
                    long Tool(string role, string type, int ms, string? content) => r.WriteEvent("event", now, Fields(
                        ("session", "claude-root"), ("uuid", type), ("created_at", midnight + ms), ("row_type", role),
                        ("block_type", type), ("tool_use_id", "use"), ("parent_uuid", role == "user" ? "tool_use" : ""),
                        ("is_sidechain", 1), ("content", content)));
                    Tool("assistant", "tool_use", 1, """{"tools":[{"type":"tool_use","index":0,"id":"use","name":"Bash","input":{"command":"echo ok"}}]}""");
                    return Tool("user", "tool_result", 5, """{"tools":[{"type":"tool_result","index":0,"id":"use"}]}""");
                });
            using (var ag = Writer(AntigravitySchema.Schema))
                ag.Run(r =>
                {
                    Set(r, "step", "ag/3", ("step_type", "PLANNER_RESPONSE"), ("created_at", midnight + 2),
                        ("tool_calls_json", """[{"name":"read_file"},{"name":"read_file"}]"""),
                        ("raw_zstd", Raw("""{"tool_calls":[{"name":"read_file","args":{"Path":"文件"}},{"name":"read_file","args":{"Path":"b"}}]}""")));
                    return Set(r, "step", "ag/3", ("status", "DONE"));
                });
            var tools = (await Run(0, ["events", .. dates])).Where(e => Str(e, "kind") == "tool").ToArray();
            Check(tools.Select(e => Str(e.GetProperty("data"), "tool")).SequenceEqual(["CommandExecution", "Bash", "read_file", "read_file", "WebSearch", "ImageGeneration", "ImageView"]),
                "default tool calls include delegated sessions, sidechains and repeated tools in a revised step");
            Check(Str(tools[4], "summary")!.Contains("original") && Str(tools[4], "summary")!.Contains("expanded") &&
                Str(tools[5], "summary")!.Contains("red umbrella"), "search query, expanded queries and revised image prompt");
            Check(Str(tools[6].GetProperty("data"), "session") == "root", "a call of a child thread belongs to the root session");
            var dispatch = (await Run(0, ["events", .. dates, "--kind", "tool", "--match", "派活"])).Single();
            var data = dispatch.GetProperty("data");
            Check(Str(dispatch, "ref") == commandRef && Str(dispatch, "at") == "2026-07-01T00:00:00+09:00" &&
                Str(dispatch, "end") == "2026-07-01T00:00:00.006+09:00" && data.GetProperty("exit_code").GetInt32() == 0 &&
                Str(data, "session") == "exec" && Str(data, "command")!.StartsWith("sh -c ") && !dispatch.GetRawText().Contains("派活"),
                "search full decoded command, expose preview and execution times");
            Check(Str(tools[1], "end") == "2026-07-01T00:00:00.005+09:00" && Str(tools[1], "summary")!.Contains("echo ok"),
                "Claude result closes a call");
            Check((await Run(0, ["events", .. dates, "--kind", "tool", "--match", "文件"])).Length == 1, "Antigravity raw arguments");
            var until = await Run(0, "said", "--around", codexRef, "--to", "2026-06-30T15:00:00.004Z");
            Check(until.Select(r => Str(r, "text")).SequenceEqual(["before", "hello\n[image]"]), "context respects --to alone");
            var since = await Run(0, "said", "--around", codexRef, "--from", "2026-06-30T15:00:00.003Z");
            Check(Str(since[0], "text") == "hello\n[image]" && since.Length == 5, "context respects --from alone");
            await Run(1, "said", "--around", codexRef, "--to", "2026-06-30T15:00:00.003Z");
            var overview = await Run(0, ["overview", .. dates]);
            foreach (var day in overview.Where(d => d.TryGetProperty("agents", out _)))
            foreach (var agent in day.GetProperty("agents").EnumerateObject())
                Check(agent.Value.GetProperty("prompts").GetInt32() == all.Count(m =>
                    Str(m, "at")![..10] == Str(day, "date") && Str(m, "source") == agent.Name), "overview matches said for " + agent.Name);
            var events = await Run(0, ["events", .. dates, "--kind", "message"]);
            Check(events.Select(e => Str(e, "ref")).SequenceEqual(withReplies.Select(m => Str(m, "ref"))) &&
                events.All(e => Str(e, "kind") == "message"), "events reuse visible replies, deduplication and agent exclusions");
            foreach (var (entry, message) in events.Zip(withReplies))
            {
                Check(Str(entry, "summary") == Str(message, "text")!.ReplaceLineEndings(" ") &&
                    !entry.TryGetProperty("observed_at", out _), "folded text and original observation time");
                foreach (var field in new[] { "session", "role", "via", "title", "cwd" })
                    Check(Str(entry.GetProperty("data"), field) == Str(message, field), "events message " + field);
            }
            var child = await Run(0, ["said", .. dates, "--session", "child", "--source", "codex", "--source", "claude"]);
            Check(child.Length == 6 && child.All(r => Str(r, "session") == "root" && Str(r, "title") == "Root"), "child session filter resolves root");
            var around = await Run(0, "said", "--around", codexRef, "--context", "1", "--replies");
            Check(around.Select(r => Str(r, "text")).SequenceEqual(["reply", "hello\n[image]", "after"]), "context counts visible messages on both sides");
            var userAround = await Run(0, "said", "--around", codexRef, "--context", "1");
            Check(Str(userAround[0], "text") == "before" && userAround.Length == 3, "context skips replies by default");
            foreach (var alias in copies)
                Check(Str((await Run(0, "said", "--around", alias, "--context", "0")).Single(), "text") == Str(c, "text"), "context accepts replay aliases");
            Check(Str((await Run(0, "said", "--around", revisionRef, "--context", "0")).Single(), "ref") == agRef, "context accepts sparse revision");
            var missing = $"codex/{codexRef.Split('/')[1]}/999999";
            var shown = await Run(1, "show", copies[0], missing, codexRef, macRef, revisionRef);
            Check(shown.Length == 5 && Str(shown[0], "kind") == "event" && Str(shown[0].GetProperty("raw"), "original") == "hello" &&
                !shown[0].GetProperty("row").TryGetProperty("raw_zstd", out _) && shown[0].GetProperty("row").GetProperty("content").GetProperty("parts")
                    .EnumerateArray().Select(p => Str(p, "type")).SequenceEqual(["text", "image", "document"]),
                "show Claude content and decompressed raw");
            Check(shown[1].TryGetProperty("error", out _) && Str(shown[1], "ref") == missing, "missing ref reports error and continues");
            var item = shown[2].GetProperty("row");
            Check(Str(shown[2], "kind") == "item" && DateTimeOffset.Parse(Str(item, "completed_at_local")!).ToUnixTimeMilliseconds() == midnight + 3 &&
                item.GetProperty("content").GetProperty("parts").GetArrayLength() == 2, "show Codex JSON and local timestamp");
            Check(Str(shown[3], "kind") == "process" && Str(shown[3].GetProperty("row"), "app_name") == "B" &&
                !shown[3].GetProperty("row").TryGetProperty("app_id", out _) && !shown[3].TryGetProperty("raw", out _), "show non-agent sparse patch");
            Check(Str(shown[4], "segment")!.StartsWith("000002-") && !shown[4].GetProperty("row").TryGetProperty("created_at", out _), "show later segment by seq");
            await Run(1, "said", "--around", missing);
            var shared = await Run(0, "show", channelRef, coverageRef);
            Check(Str(shared[0], "kind") == "channel" && Str(shared[1], "kind") == "_coverage", "show channel and coverage rows");

            now = midnight + 300_001;
            using (var more = Writer(CodexSchema.Schema))
                more.Run(r =>
                {
                    Item(r, "late", "root", "UserMessage", midnight, TranscriptSegments.TextPart("a\nb" + new string('x', 220) + "Needle"));
                    return Item(r, "exact", "root", "UserMessage", midnight + 1, TranscriptSegments.TextPart("Exactly five minutes"));
                });
            var late = (await Run(0, ["events", .. dates, "--kind", "message", "--match", "NEEDLE"])).Single();
            Check(Str(late, "observed_at") == "2026-07-01T00:05:00.001+09:00" &&
                Str(late, "summary") == "a b" + new string('x', 196) + "…" &&
                !late.GetProperty("data").GetRawText().Contains("Needle"), "search untruncated messages without exposing the body");
            var onTime = (await Run(0, ["events", .. dates, "--kind", "message", "--match", "exactly five"])).Single();
            Check(!onTime.TryGetProperty("observed_at", out _), "five minutes exactly is not backfill");

            now = midnight + 7 * 86_400_000L;
            const string broken = "<send_user_message_question_reply>[</send_user_message_question_reply>";
            const string empty = """<send_user_message_question_reply>[{"answer":""},{"answer":42}]</send_user_message_question_reply>""";
            using (var cx = Writer(CodexSchema.Schema))
                cx.Run(r =>
                {
                    Item(r, "answers", "root", "UserMessage", now, TranscriptSegments.TextPart("""
                        <send_user_message_question_reply>
                        [{"answer":"A","question":"one","questionItemId":"1"},{"answer":null},{"answer":"B"}]
                        </send_user_message_question_reply>
                        """));
                    Item(r, "broken", "root", "UserMessage", now + 1, TranscriptSegments.TextPart(broken));
                    return Item(r, "empty", "root", "UserMessage", now + 2, TranscriptSegments.TextPart(empty));
                });
            using (var claude = Writer(ClaudeSchema.Schema))
                claude.Run(r =>
                {
                    Block(r, "reminders", "user", "text", "typed", """{"parts":[{"type":"text","text":"<system-reminder>1\n2</system-reminder>\n<system-reminder>3</system-reminder>"}]}""");
                    Block(r, "background", "user", "text", "typed", """{"parts":[{"type":"text","text":"Background (from the session that started this one):\nwork"}]}""");
                    return Block(r, "mixed", "user", "text", "typed", """{"parts":[{"type":"text","text":"<system-reminder>one</system-reminder>"},{"type":"text","text":"<pasted_content>keep</pasted_content>"},{"type":"text","text":"<system-reminder>two</system-reminder>"}]}""");
                });
            string[] wrappers = ["--from", "2026-07-08", "--to", "2026-07-08", "--time-zone", "Asia/Tokyo"];
            var inputs = await Run(0, ["said", .. wrappers]);
            Check(inputs.Where(m => Str(m, "source") == "codex").Select(m => Str(m, "text")).SequenceEqual(["A\nB", broken, empty]),
                "Desktop answers and unparseable or empty answer fallback");
            Check(Str(inputs.Single(m => Str(m, "source") == "claude"), "text") == "<pasted_content>keep</pasted_content>" &&
                (await Run(0, ["said", .. wrappers, "--agents"])).Count(m => Str(m, "via") == "agent:exec") == 2,
                "Claude reminders and delegated background are agent input, mixed blocks retain typed content");
            var sessions = await Run(0, ["events", .. wrappers, "--kind", "session"]);
            Check(sessions.Single(e => Str(e, "source") == "claude").GetProperty("data").GetProperty("prompts").GetInt32() == 1,
                "session excludes synthetic prompts");
            var prompts = (await Run(0, ["overview", .. wrappers])).Single().GetProperty("agents");
            Check(prompts.GetProperty("claude").GetProperty("prompts").GetInt32() == 1 &&
                prompts.GetProperty("codex").GetProperty("prompts").GetInt32() == 3 &&
                (await Run(0, ["events", .. wrappers, "--kind", "message"])).Length == inputs.Length, "overview and events agree with said on wrappers");

            await CheckToolCopies();

            async Task CheckToolCopies()
            {
                const long day = 86_400_000;
                var start = now = midnight + 9 * day;
                long Command(SegmentRound r, string thread, string item, long? time, string? call = null) =>
                    r.WriteEvent("item", now, Fields(("thread", thread), ("item_type", "CommandExecution"), ("kind", "item_completed"),
                        ("turn_id", "turn"), ("item_id", item), ("call_id", call), ("started_at", time), ("content", command)));
                using (var cx = Writer(CodexSchema.Schema))
                    cx.Run(r =>
                    {
                        Command(r, "child", "copy", start + day);
                        Command(r, "root", "copy", start);
                        // Only the last replay connects the first item ID to the shared call ID.
                        Command(r, "root", "first-id", start + 1);
                        Command(r, "child", "first-id", start + day + 2, "same-call");
                        Command(r, "child", "second-id", start + day + 1, "same-call");
                        return Command(r, "root", "no-time", null);
                    });
                string multiRef = "", mainRef = "";
                using (var claude = Writer(ClaudeSchema.Schema))
                    claude.Run(r =>
                    {
                        long Event(string session, string uuid, int ms, string? id, string? parent = null, int side = 0, string? mixed = null) =>
                            r.WriteEvent("event", now, Fields(("session", session), ("uuid", uuid), ("created_at", start + ms),
                                ("row_type", parent == null ? "assistant" : "user"), ("parent_uuid", parent), ("is_sidechain", side),
                                ("block_type", mixed != null ? "text" : parent != null ? "tool_result" : "tool_use"),
                                ("tool_use_id", id), ("content", mixed ?? (parent == null
                                    ? $$$"""{"tools":[{"type":"tool_use","index":0,"id":"{{{id}}}","name":"Bash","input":{"command":"test"}}]}"""
                                    : $$"""{"tools":[{"type":"tool_result","index":0,"id":"{{id}}"}]}"""))));
                        var seq = Event("main", "multi", 2, "one", mixed: """
                            {"parts":[{"type":"text","text":"start"}],"tools":[
                              {"type":"tool_use","index":1,"id":"one","name":"Write","input":{"path":"hidden-path"}},
                              {"type":"tool_use","index":2,"id":"two","name":"Bash","input":{"command":"hidden-cmd"}}]}
                            """);
                        multiRef = $"claude/{claude.StreamId}/{seq}";
                        Event("main", "result1", 3, "one", "multi", mixed: """
                            {"parts":[{"type":"text","text":"note"}],"tools":[{"type":"tool_result","index":1,"id":"one"}]}
                            """);
                        Event("main", "result2", 4, "two", "result1");
                        Event("other", "same", 8, "duplicate");
                        Event("main", "same", 5, "duplicate");
                        seq = Event("main", "original", 10, "delegated");
                        mainRef = $"claude/{claude.StreamId}/{seq}";
                        Event("main", "side", 10, "delegated", side: 1);
                        Event("main", "side-result", 11, "delegated", "side", 1);
                        Event("main", "other-branch", 12, "delegated", "unrelated");
                        r.WriteEvent("event", now, Fields(("session", "main"), ("uuid", "unlinked"), ("created_at", start + 12),
                            ("row_type", "user"), ("block_type", "tool_result"), ("tool_use_id", "delegated"), ("is_sidechain", 0),
                            ("content", """{"tools":[{"type":"tool_result","index":0,"id":"delegated"}]}""")));
                        return Event("main", "main-result", 13, "delegated", "original");
                    });
                string argsRef = "", completedRef = "";
                using (var ag = Writer(AntigravitySchema.Schema))
                    ag.Run(r =>
                    {
                        var seq = Set(r, "step", "c/1", ("step_type", "PLANNER_RESPONSE"), ("created_at", start),
                            ("tool_calls_json", """[{"name":"read"}]"""), ("raw_zstd", Raw("""{"tool_calls":[{"name":"read","args":{"x":1}}]}""")));
                        argsRef = $"antigravity/{ag.StreamId}/{seq}";
                        Set(r, "step", "c/1", ("status", "ARCHIVED"), ("raw_zstd", Raw("""{"step_index":1,"status":"ARCHIVED"}""")));
                        return Set(r, "step", "c/2", ("created_at", start + 1), ("status", "RUNNING"));
                    });
                now += day;
                File.Delete(store.SegmentPointerFile("facts", "codex"));
                using (var cx = Writer(CodexSchema.Schema)) cx.Run(r => Command(r, "root", "no-time", null));
                File.Delete(store.SegmentPointerFile("facts", "antigravity"));
                using (var ag = Writer(AntigravitySchema.Schema))
                    ag.Run(r =>
                    {
                        var seq = Set(r, "step", "c/2", ("created_at", start + 1), ("status", "DONE"),
                            ("tool_calls_json", """[{"name":"read_file"}]"""));
                        completedRef = $"antigravity/{ag.StreamId}/{seq}";
                        return seq;
                    });

                string[] query = ["events", "--kind", "tool", "--time-zone", "Asia/Tokyo"];
                var first = await Run(0, [.. query, "--from", "2026-07-10", "--to", "2026-07-10"]);
                var second = await Run(0, [.. query, "--from", "2026-07-11", "--to", "2026-07-11"]);
                var both = await Run(0, [.. query, "--from", "2026-07-10", "--to", "2026-07-11"]);
                var multi = first.Where(e => Str(e, "ref") == multiRef).ToArray();
                var errors = new List<string>();
                void Expect(bool ok, string name) { if (!ok) errors.Add(name); }
                Expect(!second.Any(e => Str(e, "source") == "codex") &&
                    both.Count(e => Str(e, "source") == "codex") == 3, "CodexCopiedHistory");
                Expect(multi.Select(e => Str(e.GetProperty("data"), "tool")).SequenceEqual(["Write", "Bash"]) &&
                    multi.Select(e => Str(e, "end")).SequenceEqual(["2026-07-10T00:00:00.003+09:00", "2026-07-10T00:00:00.004+09:00"]) &&
                    (await Run(0, [.. query, "--from", "2026-07-10", "--match", "hidden-cmd"])).Length == 1, "ClaudeMultiBlock");
                Expect(!first.Any(e => Str(e.GetProperty("data"), "session") == "other") &&
                    first.Any(e => Str(e, "at") == "2026-07-10T00:00:00.005+09:00"), "ClaudeCopiedSession");
                Expect(first.Any(e => Str(e, "ref") == mainRef && Str(e, "end") == "2026-07-10T00:00:00.013+09:00"), "ClaudeResultChain");
                Expect((await Run(0, [.. query, "--from", "2026-07-10", "--match", "x=1"])).Any(e => Str(e, "ref") == argsRef),
                    "AntigravitySparseToolRef");
                Expect(first.Any(e => Str(e, "ref") == completedRef), "AntigravityCompletedCopy");
                Expect(!second.Any(e => Str(e.GetProperty("data"), "session") == "root") &&
                    first.Length + second.Length == both.Length, "CodexUndatedReplay");
                Check(errors.Count == 0, string.Join(", ", errors));
            }

            now = midnight + 15 * 86_400_000L;
            using (var claude = Writer(ClaudeSchema.Schema))
                claude.Run(r =>
                {
                    Block(r, "parts", "user", "text", null, """{"parts":[{"type":"text","text":"typed"},{"type":"image"},{"type":"text","text":"tail"}]}""",
                        session: "parts", line: Raw("""{"message":{"content":"wrong fallback"}}"""));
                    Block(r, "image", "user", "image", null, """{"parts":[{"type":"image"},{"type":"text","text":""},{"type":"text","text":"look"}]}""",
                        session: "parts", entrypoint: "claude-vscode");
                    Block(r, "mixed", "user", "text", null, """{"parts":[{"type":"text","text":"note"}],"tools":[{"type":"tool_result","index":1,"id":"t"}]}""", session: "parts");
                    Block(r, "output", "user", "tool_result", "typed", """{"parts":[{"type":"text","text":"output"}],"tools":[{"type":"tool_result","index":0,"id":"t"}]}""", session: "parts");
                    Block(r, "slash", "user", "image", null, """{"parts":[{"type":"image"},{"type":"text","text":"<local-command-stdout>ok"},{"type":"text","text":"ignore"}]}""", session: "parts");
                    return Block(r, "multi", "assistant", "text", null, """{"parts":[{"type":"text","text":"a"},{"type":"text","text":"b"}]}""", session: "parts");
                });
            string[] dialogueDates = ["--from", "2026-07-16", "--to", "2026-08-17", "--time-zone", "Asia/Tokyo"];
            var parts = await Run(0, ["said", .. dialogueDates, "--session", "parts", "--replies"]);
            Check(parts.Select(m => Str(m, "text")).SequenceEqual(["typed\n[image]\ntail", "[image]\n\nlook", "a\nb"]), "Claude ordered parts without raw recovery, and interactive entrypoint");

            // A migrated message needs only structured blocks, even when every call shares one event ref.
            var indices = Enumerable.Range(1, 10);
            using (var claude = Writer(ClaudeSchema.Schema))
                claude.Run(r =>
                {
                    var calls = new JsonArray();
                    var results = new JsonArray();
                    foreach (var index in indices)
                    {
                        calls.Add(new JsonObject
                        {
                            ["type"] = "tool_use", ["index"] = index, ["id"] = $"batch-{index}", ["name"] = "Read",
                            ["input"] = new JsonObject { ["index"] = index }
                        });
                        results.Add(new JsonObject { ["type"] = "tool_result", ["index"] = index - 1, ["id"] = $"batch-{index}" });
                    }
                    Block(r, "batch", "assistant", "text", null, TranscriptSegments.TextPart("start", calls));
                    return r.WriteEvent("event", now + 1, Fields(("session", "claude-root"), ("uuid", "batch-results"),
                        ("parent_uuid", "batch"), ("created_at", now + 1), ("row_type", "user"), ("block_type", "tool_result"),
                        ("is_sidechain", 0), ("content", new JsonObject { ["tools"] = results }.ToJsonString())));
                });
            var batch = AgentQuery.Read(store, new(TimeZoneInfo.Utc, now, now + 2)).Single(a => a.Source == "claude").Tools.ToArray();
            Check(batch.Select(e => e.Value.Index).SequenceEqual(indices.Cast<int?>()) &&
                batch.All(e => e.Value.End == now + 1 && e.Value.Input == $"index={e.Value.Index}"), "Ten calls and results without raw data");

            string original = "", revision = "", otherBranch = "";
            using (var chat = Writer(ChatGptSchema.Schema))
            {
                chat.Run(r =>
                {
                    Set(r, "conversation", "cloud", ("title", "Cloud"), ("current_message", "a"), ("detail_at", now));
                    Set(r, "message", "cloud/u", ("created_at", now), ("role", "user"),
                        ("content", """{"parts":[{"type":"audio_transcript","text":"voice"},{"type":"document"}]}"""));
                    var branchSeq = Set(r, "message", "cloud/b", ("previous_message", "u"), ("created_at", now+1), ("role", "assistant"),
                        ("content", """{"parts":[{"type":"text","text":"other branch"}]}"""));
                    otherBranch = $"chatgpt/{chat.StreamId}/{branchSeq}";
                    var seq = Set(r, "message", "cloud/a", ("previous_message", "u"), ("created_at", now+2), ("role", "assistant"),
                        ("content", """{"parts":[{"type":"text","text":"draft"}]}"""));
                    original = $"chatgpt/{chat.StreamId}/{seq}";
                    return seq;
                });
                now += 31 * 86_400_000L;
                var seq = chat.Run(r =>
                {
                    Set(r, "conversation", "cloud", ("current_message", "job"), ("detail_at", now));
                    Set(r, "message", "cloud/job", ("previous_message", "a"), ("role", "assistant"), ("created_at", now),
                        ("automation_id", "morning"), ("content", """{"parts":[{"type":"text","text":"scheduled"}]}"""));
                    return Set(r, "message", "cloud/a", ("content", """{"parts":[{"type":"text","text":"answer"}]}"""),
                        ("raw_zstd", Raw("""{"id":"a"}""")));
                });
                revision = $"chatgpt/{chat.StreamId}/{seq}";
            }
            var cloud = await Run(0, ["said", .. dialogueDates, "--source", "chatgpt"]);
            Check(cloud.Length == 1 && Str(cloud[0], "text") == "voice\n[document]" && Str(cloud[0], "title") == "Cloud", "ChatGPT human input");
            foreach (var address in new[] { original, revision })
            {
                var context = await Run(0, "said", "--around", address, "--replies");
                Check(context.Select(m => Str(m, "text")).SequenceEqual(["voice\n[document]", "answer", "scheduled"]) &&
                    Str(context[1], "ref") == revision, "ChatGPT current path, revision and scheduled message across rollover");
            }
            var oldContext = await Run(0, "said", "--around", otherBranch, "--replies");
            Check(oldContext.Select(m => Str(m, "text")).SequenceEqual(["voice\n[document]", "other branch"]),
                "An old branch ref resolves its own path without mixing in a sibling");
            var rawChat = (await Run(0, "show", revision)).Single();
            Check(Str(rawChat.GetProperty("raw"), "id") == "a", "ChatGPT raw message");
            var chatEvents = await Run(0, ["events", .. dialogueDates, "--source", "chatgpt"]);
            Check(chatEvents.Count(e => Str(e, "kind") == "message") == 3 &&
                chatEvents.Where(e => Str(e, "kind") == "session").Select(e => e.GetProperty("data").GetProperty("prompts").GetInt64()).SequenceEqual([1L, 0L]),
                "ChatGPT event and session counts");
            // A later observation in another stream may only contain the last page, without a link to the prompt.
            File.Delete(store.SegmentPointerFile("facts", "chatgpt"));
            now += 1000;
            using (var copy = Writer(ChatGptSchema.Schema))
                copy.Run(r =>
                {
                    Set(r, "conversation", "cloud", ("detail_at", now), ("current_message", "a"));
                    Set(r, "message", "cloud/a", ("role", "assistant"), ("created_at", midnight+15*86_400_000L+2),
                        ("updated_at", now - 1500), ("content", """{"parts":[{"type":"text","text":"newer answer"}]}"""));
                    return Set(r, "message", "cloud/a", ("updated_at", now));
                });
            File.Delete(store.SegmentPointerFile("facts", "chatgpt"));
            now += 1000;
            using (var stale = Writer(ChatGptSchema.Schema))
                stale.Run(r => Set(r, "message", "cloud/a", ("role", "assistant"), ("created_at", midnight+15*86_400_000L+2),
                    ("updated_at", now - 2000), ("content", """{"parts":[{"type":"text","text":"older cache"}]}""")));
            var merged = await Run(0, "said", "--around", original, "--replies");
            Check(merged.Select(m => Str(m, "text")).SequenceEqual(["voice\n[document]", "newer answer"]), "A rebuilt stream cannot overwrite newer content or erase earlier links");
            var rootSession = chatEvents.First(e => Str(e, "kind") == "session");
            Check(Str(rootSession.GetProperty("data"), "last_ref") == revision, "Session and dialogue must point to the same revision");
            // A second host cached the same prompt but has a different page on the active branch.
            var localRef = Str(cloud.Single(), "ref")!;
            File.Delete(store.SegmentPointerFile("facts", "chatgpt"));
            string peerRef, peerPath;
            now += 1000;
            using (var peer = Writer(ChatGptSchema.Schema))
            {
                peerPath = peer.CurrentPath;
                var seq = peer.Run(r =>
                {
                    Set(r, "conversation", "cloud", ("detail_at", now - 10_000), ("current_message", "u"));
                    return Set(r, "message", "cloud/u", ("role", "user"), ("created_at", midnight + 15 * 86_400_000L),
                        ("content", """{"parts":[{"type":"audio_transcript","text":"voice"},{"type":"document"}]}"""));
                });
                peerRef = $"chatgpt/{peer.StreamId}/{seq}";
            }
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = peerPath, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    UPDATE _segment SET platform='windows',hardware_uuid='test-peer',machine_guid='test-peer';
                    UPDATE _runs SET host_json='{"hostName":"chat-peer"}'
                    """;
                cmd.ExecuteNonQuery();
            }
            var combined = await Run(0, ["said", .. dialogueDates, "--source", "chatgpt"]);
            Check(combined.Length == 1, "one ChatGPT message per conversation and message ID across devices");
            void CheckCloud(JsonElement line)
            {
                Check(Str(line, "device") == null && Str(line, "device_name") == null && Str(line, "ref") == localRef,
                    "a shared prompt has no known behavior device and keeps the first address");
                var seen = line.GetProperty("observed_by").EnumerateArray().ToArray();
                Check(seen.Select(s => Str(s, "ref")).SequenceEqual([localRef, peerRef]) &&
                    seen.Select(s => Str(s, "device")).Distinct().Count() == 2 && Str(seen[1], "device_name") == "chat-peer",
                    "both observation devices and their exact refs in observation order");
            }
            CheckCloud(combined[0]);
            foreach (var address in new[] { peerRef, localRef })
            {
                var context = await Run(0, "said", "--around", address, "--replies");
                Check(context.Select(m => Str(m, "text")).SequenceEqual(["voice\n[document]", "newer answer"]),
                    "either observer ref resolves the merged branch and newest body");
                CheckCloud(context[0]);
            }
            var branch = await Run(0, "said", "--around", otherBranch, "--replies");
            Check(branch.Select(m => Str(m, "text")).SequenceEqual(["voice\n[document]", "other branch"]),
                "a second host's active head leaves the other branch addressable");
            CheckCloud(branch[0]);
            var combinedEvents = await Run(0, ["events", .. dialogueDates, "--source", "chatgpt"]);
            Check(combinedEvents.Count(e => Str(e, "kind") == "message") == 2 &&
                combinedEvents.Count(e => Str(e, "kind") == "session") == 1, "cloud events and sessions are emitted once");
            CheckCloud(combinedEvents.Single(e => Str(e, "kind") == "message" && Str(e.GetProperty("data"), "role") == "user"));
            var combinedRange = new QueryRange(TimeZoneInfo.Utc, midnight, now + 1);
            var activity = AgentQuery.Read(store, combinedRange).Single(a => a.Source == "chatgpt");
            Check(activity.Device == null && activity.Activity.Count() == 2, "agent activity shares the global ChatGPT tree");
            foreach (var summary in new[] { false, true })
            {
                var report = DayQuery.Read(store, combinedRange, summary);
                var chat = report.Accounts.Single(a => a.Source == "chatgpt");
                Check(chat.Account == null && chat.Activities["message"] == 2 && chat.Activities["session"] == 1 &&
                    chat.Sessions.Single().Prompts == 1 && report.Devices.All(d => !d.Rows.ContainsKey("chatgpt")),
                    "merged ChatGPT messages and sessions count once outside device totals");
            }
            // All three versions share one service timestamp. The final answer repeats the first one.
            File.Delete(store.SegmentPointerFile("facts", "chatgpt"));
            using (var variants = Writer(ChatGptSchema.Schema))
            {
                var first = variants.Run(r =>
                {
                    Set(r, "conversation", "variants", ("current_message", "m"), ("detail_at", now));
                    long Body(string text) => Set(r, "message", "variants/m", ("created_at", midnight + 15 * 86_400_000L), ("role", "user"),
                        ("updated_at", midnight + 15 * 86_400_000L + 2), ("content", $$$"""{"parts":[{"type":"text","text":"{{{text}}}"}]}"""));
                    var first = Body("original");
                    now++;
                    Body("alternate");
                    now++;
                    Body("original");
                    return first;
                });
                var entry = (await Run(0, ["said", .. dialogueDates, "--session", "variants"])).Single();
                Check(Str(entry, "text") == "original" && Str(entry, "ref") == $"chatgpt/{variants.StreamId}/{first}",
                    "a winning body cites its earliest identical version even across a competing variant");
            }
            Console.WriteLine("PASS: said transcripts, root sessions, context and raw fact addresses");

            async Task<JsonElement[]> Run(int code, params string[] args)
            {
                using var output = new StringWriter();
                var result = await Commands.Create(null, output).Parse(["--store", store.Root, .. args])
                    .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
                Check(result == code, $"exit code {result} for {string.Join(' ', args)}");
                return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
                {
                    using var doc = JsonDocument.Parse(line);
                    return doc.RootElement.Clone();
                }).ToArray();
            }
        }
        finally { DeleteFixture(temp); }

        static Dictionary<string, object?> Fields(params (string Key, object? Value)[] fields) => fields.ToDictionary(p => p.Key, p => p.Value);
        static string? Str(JsonElement row, string key) => row.GetProperty(key).GetString();
    }
}
