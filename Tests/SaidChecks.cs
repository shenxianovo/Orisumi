#:project ../Host/Cli/Orisumi.Cli.csproj
#:property AssemblyName=SaidChecks
#:property PublishAot=false

using System.CommandLine;
using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using ZstdSharp;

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
    var copies = new List<string>();
    var aliases = new List<string>();
    for (var i = 0; i < 2; i++)
    {
        if (i == 1) File.Delete(store.SegmentPointerFile("facts", "claude"));
        using var claude = Writer(ClaudeSchema.Schema);
        claude.Run(r =>
        {
            Set(r, "session", "claude-root", ("custom_title", ""), ("ai_title", "Claude thread"));
            Set(r, "session", "claude-child", ("parent_session", "claude-root"));
            var seq = Block(r, "question", "user", "text", "typed", """{"text":"first"}""", line: raw);
            copies.Add($"claude/{claude.StreamId}/{seq}");
            // Logs without promptSource; only the second stream kept the raw line with the typed block after an IDE notice.
            Block(r, "legacy", "user", "text", null, """{"text":"typed long ago"}""");
            Block(r, "command", "user", "text", null, """{"text":"<command-name>/model</command-name>"}""");
            Block(r, "interrupt", "user", "text", null, """{"text":"[Request interrupted by user]"}""");
            Block(r, "pasted", "user", "text", null, """{"text":"<html></html>\ncan it sort by date"}""");
            Block(r, "notice", "user", "text", null, """{"text":"[Inbox notice]"}""", entrypoint: "sdk-cli");
            Block(r, "blank", "assistant", "text", null, """{"text":"\n"}""");
            Block(r, "ide", "user", "text", "sdk", """{"text":"<ide_opened_file>x</ide_opened_file>"}""", line: i == 0 ? null :
                Raw("""{"message":{"content":[{"type":"text","text":"<ide_opened_file>x</ide_opened_file>"},{"type":"text","text":"real words"}]}}"""));
            Block(r, "question", "user", "image", "typed", null);
            seq = Block(r, "question", "user", "document", "typed", null);
            aliases.Add($"claude/{claude.StreamId}/{seq}");
            Block(r, "reply", "assistant", "text", null, """{"text":"answer"}""");
            return Block(r, "side", "user", "text", null, """{"text":"side"}""", 1, "claude-child");
        });
    }

    const string user = """{"content":[{"type":"text","text":"hello"},{"type":"local_image","path":"x"}]}""";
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
            Item(r, "review", "guardian", "UserMessage", midnight + 1, "review this");
            Item(r, "voice", "root", "UserMessage", midnight + 7, """{"content":[{"type":"text","text":"<realtime_delegation>\n  <input>keep going</input>\n  <transcript_delta>user: hello\nuser: keep going</transcript_delta>\n</realtime_delegation>"}]}""");
            Item(r, "browser", "root", "UserMessage", midnight + 8, """{"content":[{"type":"text","text":"\n# Files mentioned by the user:\n\n## notes.txt: /tmp/notes.txt\n<in-app-browser-context source=\"ambient-ui-state\">\n- Current URL: x\n</in-app-browser-context>\n\n## My request:\nfix the width"}]}""");
            Item(r, "wake", "root", "UserMessage", midnight + 9, """{"content":[{"type":"text","text":"<heartbeat>\n  <instructions>keep working</instructions>\n</heartbeat>"}]}""");
            Item(r, "center", "child", "UserMessage", midnight + 6, user);
            Item(r, "before", "root", "UserMessage", midnight - 1, "before");
            Item(r, "reply", "root", "AgentMessage", midnight, """{"content":[{"type":"Text","text":"reply"}]}""");
            Item(r, "delegated", "exec", "UserMessage", midnight + 1, user);
            Item(r, "task", "child", "UserMessage", midnight + 2, user);
            var seq = Item(r, "center", "root", "UserMessage", midnight + 3, user);
            codexRef = $"codex/{cx.StreamId}/{seq}";
            Item(r, "after", "root", "UserMessage", midnight + 4, "after");
            return Item(r, "tail", "root", "UserMessage", midnight + 5, "tail");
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
        "Claude legacy prompts, raw blocks, replay dedup and exclusions");
    var c = all.First(r => Str(r, "text") == "first\n[image]\n[document]");
    Check(copies.Contains(Str(c, "ref")!) && Str(c, "title") == "Claude thread" && Str(c, "cwd") == "/claude" && Str(c, "via") == "typed",
        "Claude first block and day metadata");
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
        .SetEquals([("claude-root", "agent:sidechain"), ("root", "agent:subagent"), ("exec", "agent:exec"), ("guardian", "agent:subagent"), ("root", "agent:automation"),
            ("ag", "agent:subagent")]), "agent origins");
    Check(withAgents.Count(r => Str(r, "session") == "root" && Str(r, "via") == "agent:subagent") == 1, "child copies of parent messages are not new input");
    var withReplies = await Run(0, ["said", .. dates, "--replies"]);
    var replies = withReplies.Where(r => Str(r, "role") == "assistant").ToArray();
    Check(replies.Select(r => Str(r, "text")).Order().SequenceEqual(["answer", "planner", "reply"]) && replies.All(r => Str(r, "via") == null),
        "visible replies from all three sources");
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
    var around = await Run(0, "said", "--around", codexRef, "--context", "1", "--replies", "--from", "1999-01-01", "--to", "1999-01-01");
    Check(around.Select(r => Str(r, "text")).SequenceEqual(["reply", "hello\n[image]", "after"]), "context counts visible messages on both sides");
    var userAround = await Run(0, "said", "--around", codexRef, "--context", "1");
    Check(Str(userAround[0], "text") == "before" && userAround.Length == 3, "context skips replies by default");
    foreach (var alias in aliases)
        Check(Str((await Run(0, "said", "--around", alias, "--context", "0")).Single(), "text") == Str(c, "text"), "context accepts replay and block aliases");
    Check(Str((await Run(0, "said", "--around", revisionRef, "--context", "0")).Single(), "ref") == agRef, "context accepts sparse revision");
    var missing = $"codex/{codexRef.Split('/')[1]}/999999";
    var shown = await Run(1, "show", copies[0], missing, codexRef, macRef, revisionRef);
    Check(shown.Length == 5 && Str(shown[0], "kind") == "event" && Str(shown[0].GetProperty("raw"), "original") == "hello" &&
        !shown[0].GetProperty("row").TryGetProperty("raw_zstd", out _) && Str(shown[0].GetProperty("row").GetProperty("content"), "text") == "first",
        "show Claude content and decompressed raw");
    Check(shown[1].TryGetProperty("error", out _) && Str(shown[1], "ref") == missing, "missing ref reports error and continues");
    var item = shown[2].GetProperty("row");
    Check(Str(shown[2], "kind") == "item" && DateTimeOffset.Parse(Str(item, "completed_at_local")!).ToUnixTimeMilliseconds() == midnight + 3 &&
        item.GetProperty("content").GetProperty("content").GetArrayLength() == 2, "show Codex JSON and local timestamp");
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
            Item(r, "late", "root", "UserMessage", midnight, "a\nb" + new string('x', 220) + "Needle");
            return Item(r, "exact", "root", "UserMessage", midnight + 1, "Exactly five minutes");
        });
    var late = (await Run(0, ["events", .. dates, "--kind", "message", "--match", "NEEDLE"])).Single();
    Check(Str(late, "observed_at") == "2026-07-01T00:05:00.001+09:00" &&
        Str(late, "summary") == "a b" + new string('x', 196) + "…" &&
        !late.GetProperty("data").GetRawText().Contains("Needle"), "search untruncated messages without exposing the body");
    var onTime = (await Run(0, ["events", .. dates, "--kind", "message", "--match", "exactly five"])).Single();
    Check(!onTime.TryGetProperty("observed_at", out _), "five minutes exactly is not backfill");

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
finally
{
    foreach (var file in temp.EnumerateFiles("*.sqlite", SearchOption.AllDirectories))
        if (file.IsReadOnly) Store.SetReadOnly(file.FullName, false);
    temp.Delete(true);
}

static Dictionary<string, object?> Fields(params (string Key, object? Value)[] fields) => fields.ToDictionary(p => p.Key, p => p.Value);
static string? Str(JsonElement row, string key) => row.GetProperty(key).GetString();
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
