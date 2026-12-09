#:project ../Host/Cli/Orisumi.Cli.csproj
#:property AssemblyName=DayChecks
#:property PublishAot=false

using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Cli.Day;
using Orisumi.Core;

var day = DayRange.Create("2026-11-01", "America/New_York");
Equal(25 * 3_600_000L, day.To - day.From, "fall-back date is 25 hours");
Equal("2026-11-01T00:00:00-04:00", day.Format(day.From), "offset before fall-back");
Equal("2026-11-02T00:00:00-05:00", day.Format(day.To), "offset after fall-back");
var spring = DayRange.Create("2026-03-08", "America/New_York");
Equal(23 * 3_600_000L, spring.To - spring.From, "spring-forward date is 23 hours");

var today = DayRange.Create(null, "UTC");
Check(DayRange.Create(null, null).Zone.HasIanaId, "local query zone uses its IANA identifier");
Check(today.To <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() && today.To > today.From, "today ends now, not at midnight");
var terminal = new DayApp("Terminal", "com.apple.Terminal");
var titleTotals = DayDevice.TitleTotals([
    new(0, 40_000, new(terminal, "a", null), 40_000),
    new(40_000, 41_000, new(terminal, null, null), 0),
    new(41_000, 71_000, new(terminal, "a", null), 10_000),
    new(71_000, 80_000, new(terminal, "b", null), 9_000),
], 60_000).ToArray();
Check(titleTotals is [{ Title: "a", Foreground: 70_000, Active: 50_000 }], "title totals add separate segments and drop short titles");

var skippedMidnight = DayRange.Create("2024-03-10", "America/Havana");
Equal("2024-03-10T01:00:00-04:00", skippedMidnight.Format(skippedMidnight.From), "skipped midnight starts at first valid local time");

var runs = new Dictionary<long, DaySpan<long>>
{
    [1] = new(day.From - 40, day.From + 100, 1),
    [2] = new(day.To - 100, day.To + 40, 2),
};
var spans = DayTimeline.Values(day, runs, new DayChange<string>[]
{
    new(new(1, 2, day.From + 20), "next"),
    new(new(1, 1, day.From - 20), "initial"),
    new(new(2, 1, day.To - 200), "late"),
    new(new(3, 1, day.From), "no run"),
}).ToArray();
Check(spans.SequenceEqual([
    new(day.From, day.From + 20, "initial"),
    new(day.From + 20, day.From + 100, "next"),
    new(day.To - 100, day.To, "late"),
]), "intervals follow run sequence and clip to both day and run");
var interrupted = DayTimeline.Values(day, runs, new DayChange<string>[]
{
    new(new(1, 1, day.From - 20), "initial"),
    new(new(1, 3, day.From + 40), "during interruption"),
    new(new(1, 5, day.From + 80), "fresh initial"),
}, position => position.Sequence switch { 1 => day.From + 30, 3 => null, _ => long.MaxValue });
Check(interrupted.SequenceEqual([
    new(day.From, day.From + 30, "initial"),
    new(day.From + 80, day.From + 100, "fresh initial"),
]), "channel cutoff ends a value and requires a fresh initial row");

var temp = Directory.CreateTempSubdirectory("orisumi-day-");
try
{
    var store = new Store(temp.FullName);
    var from = day.From;
    var now = from - 86_400_000;
    SegmentStreamWriter Writer(StreamSchema schema) => new(store.Root, schema, "fixture", clockUtcMs: () => now);

    using (var statements = Writer(StatementsSchema.Schema))
        statements.Run(r => r.WriteState("statement", "rule/titles", "set", now, "cli", Fields(("kind", "title_rules"), ("body_json", """
            {"rules":[{"field":"window_title","pattern":" #[0-9]+$","replacement":""},{"field":"tab_title","pattern":"[0-9]+","replacement":"N"}]}
            """))));
    var platform = HostIdentity.Read().Platform;
    var chromeId = platform == "windows" ? "chrome.exe" : "com.google.Chrome";
    using (var desktop = Writer(DesktopSchema.For(platform)))
    {
        desktop.Run(r =>
        {
            Set(r, "process", "p", ("app_name", "Chrome"), ("app_id", chromeId));
            Set(r, "window", "w", ("process", "p"), ("title", "Document #2"));
            Set(r, "focus", "", ("process", "p"), ("window", "w"));
            return Set(r, "system", "", ("afk_state", "active"), ("time_zone", "Asia/Tokyo"));
        });
        now = from + 100;
        desktop.Run(r => Set(r, "system", "", ("locked", 1)));
        now += 100;
        desktop.Run(r => Set(r, "system", "", ("asleep", 1)));
        now += 100;
        desktop.Run(r => Set(r, "system", "", ("asleep", 0), ("locked", 0), ("user_active", 0)));
        now += 100;
        desktop.Run(r => Set(r, "system", "", ("user_active", 1)));
        now = from + 1000;
        Check(store.LatestSegments("facts", platform, desktop.StreamId).Count == 2, "desktop run crossed UTC month");
    }
    now = from;
    using (var browser = Writer(BrowserSchema.Schema))
    {
        void Tab() => browser.Run(r =>
        {
            var obs = Set(r, "browser", "b", ("focused_window", "w"));
            r.WriteState("window", "w", "set", now, null, Fields(("active_tab", "t")), obsSeq: obs);
            return r.WriteState("tab", "t", "set", now, null, Fields(("url", "https://example.test"), ("title", "Page 1")), obsSeq: obs);
        });
        Tab();
        browser.Run(r =>
        {
            foreach (var local in new[] { 0, 1 })
                r.WriteEvent("visit", now, Fields(("browser", "chrome"), ("profile_id", "a"), ("visit_id", local.ToString()),
                    ("url", "url"), ("visited_at", now), ("is_local", local), ("transition", "typed")));
            Set(r, "page", "page", ("browser", "chrome"), ("profile_id", "a"), ("url", "url"), ("title", "Old"));
            Set(r, "download", "file", ("url", "original"), ("started_at", now));
            r.WriteCoverage("tabs", "snapshot", from + 10, from + 20, "snapshot_timeout");
            return r.WriteCoverage("tabs", "snapshot", from + 40, from + 50, "reconciliation_changed");
        });
        now += 20;
        Tab();
        now += 30;
        Tab();
        now = from + 60;
        browser.Run(r => r.WriteChannel(now, "tabs", 0));
        now += 10;
        browser.Run(r => r.WriteChannel(now, "tabs", 1));
        now += 10;
        Tab();
        now = from + 1000;
        browser.Stop();
    }
    now = day.To + 86_400_000;
    using (var later = Writer(BrowserSchema.Schema))
        later.Run(r =>
        {
            Set(r, "page", "page", ("title", "Latest"));
            Set(r, "download", "file", ("final_url", "redirect"), ("local_path", "/tmp/file"), ("state", "complete"));
            return r.WriteState("download", "file", "gone", now, null);
        });

    now = from;
    using (var claude = Writer(ClaudeSchema.Schema))
        claude.Run(r =>
        {
            Set(r, "session", "c", ("ai_title", "Claude"), ("custom_title", "Task"));
            return r.WriteEvent("event", now, Fields(("session", "c"), ("uuid", "1"), ("row_type", "user"),
                ("prompt_source", "human"), ("cwd", "/c"), ("git_branch", "main"), ("created_at", now), ("is_sidechain", 0)));
        });
    using (var codex = Writer(CodexSchema.Schema))
        codex.Run(r =>
        {
            Set(r, "thread", "child", ("parent_thread", "parent"));
            return r.WriteEvent("item", now, Fields(("thread", "child"), ("kind", "item"), ("item_type", "UserMessage"), ("completed_at", now)));
        });
    File.Delete(store.SegmentPointerFile("facts", "codex"));
    now = day.To + 55;
    using (var parent = Writer(CodexSchema.Schema))
        parent.Run(r => Set(r, "thread", "parent", ("name", "Parent"), ("cwd", "/p"), ("git_branch", "dev")));

    now = from;
    using (var ag = Writer(AntigravitySchema.Schema))
        ag.Run(r =>
        {
            Set(r, "conversation", "ag", ("title", "Plan"), ("workspace_uris", "[\"file:///tmp/my%20workspace\",\"file:///other\"]"));
            Set(r, "step", "ag/7", ("conversation", "ag"), ("step_index", 7), ("step_type", "USER_INPUT"), ("created_at", now));
            now += 45;
            return Set(r, "step", "ag/7", ("step_type", "USER_INPUT"), ("status", "DONE"));
        });

    now = from;
    string winPath;
    if (platform == "windows") File.Delete(store.SegmentPointerFile("facts", "windows"));
    using (var windows = Writer(DesktopSchema.For("windows")))
    {
        windows.Run(r =>
        {
            Set(r, "process", "chrome", ("app_id", ""), ("app_name", ""), ("executable_path", @"C:\Apps\Chrome.EXE"));
            Set(r, "focus", "", ("process", "chrome"));
            return Set(r, "system", "", ("afk_state", "active"));
        });
        now += 200;
        winPath = windows.CurrentPath;
    }
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = winPath, Pooling = false }.ToString()))
    {
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """UPDATE _segment SET platform='windows',hardware_uuid='win-fixture'; UPDATE _runs SET host_json='{"host_name":"Windows fixture"}'""";
        cmd.ExecuteNonQuery();
    }

    using var output = new StringWriter();
    var command = Commands.Create(null, output);
    Equal(0, await command.Parse(["day", "--store", store.Root, "--date", "2026-11-01", "--time-zone", "America/New_York"])
        .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }), "day succeeds");
    using var doc = JsonDocument.Parse(output.ToString());
    var devices = Rows(doc.RootElement, "devices");
    var win = devices.Single(d => Text(d, "name") == "Windows fixture");
    var winApp = Rows(win, "attention").Single();
    Check(Text(winApp, "app") == "Chrome.EXE" && Text(winApp, "app_id") == "chrome.exe", "Windows executable fallback");
    var localDevice = devices.Single(d => Rows(d, "databases").Any(row => Text(row, "source") == "claude"));
    Check(localDevice.GetProperty("this_host").GetBoolean(), "local streams match this host");
    Check(Rows(localDevice, "databases").All(d => d.GetProperty("missing").GetArrayLength() == 0 && Store.IsStreamId(Text(d, "database"))),
        "day reports stream IDs and empty missing lists");
    Equal(700L, localDevice.GetProperty("summary").GetProperty("active_ms").GetInt64(), "presence priorities in milliseconds");
    Check(Rows(localDevice, "presence").Select(p => Text(p, "state")).SequenceEqual(["active", "locked", "asleep", "session_inactive", "active", "unobserved"]),
        "presence across month rollover");
    Check(localDevice.GetProperty("time_zones")[0].GetString() == "Asia/Tokyo", "time zone carried through rollover");
    var attention = Rows(localDevice, "attention");
    Check(attention.All(a => Text(a, "title") == "Document"), "statement window title rule");
    Check(attention.Where(a => a.GetProperty("tab").ValueKind == JsonValueKind.Object)
        .All(a => Text(a.GetProperty("tab"), "title") == "Page N"), "statement tab title rule");
    foreach (var (at, focused) in new[] { (0, true), (10, false), (20, true), (40, false), (50, true), (60, false), (70, false), (80, true) })
        Equal(focused, attention.Single(a => At(a, "start") <= from + at && At(a, "end") > from + at)
            .GetProperty("tab").ValueKind == JsonValueKind.Object, $"focus at {at}");
    var visit = Rows(localDevice, "visits").Single();
    Check(Text(visit, "title") == "Latest" && Text(visit, "transition") == "typed", "local visit with latest page title");
    var download = Rows(localDevice, "downloads").Single();
    Check(Text(download, "url") == "redirect" && Text(download, "state") == "complete" && Text(download, "path") == "/tmp/file",
        "erased download retains its final metadata");
    var sessions = Rows(localDevice, "agent_sessions").ToDictionary(a => Text(a, "source")!);
    Check(Text(sessions["claude"], "title") == "Task" && Text(sessions["claude"], "cwd") == "/c" && sessions["claude"].GetProperty("prompts").GetInt32() == 1,
        "Claude prompt and metadata");
    Check(Text(sessions["codex"], "id") == "parent" && Text(sessions["codex"], "title") == "Parent" &&
        Text(sessions["codex"], "git_branch") == "dev" && sessions["codex"].GetProperty("subagents").GetInt32() == 1, "cross-stream ancestor");
    Check(Text(sessions["antigravity"], "cwd") == "/tmp/my workspace" && sessions["antigravity"].GetProperty("prompts").GetInt32() == 1 &&
        At(sessions["antigravity"], "end") == from + 45, "Antigravity workspace and sparse step revisions");

    // Regression checks for Slice 3A review findings (P1-1, P1-2, P1-3, P1-4, P1-5, P1-11, P2).
    var regStore = new Store(Path.Combine(temp.FullName, "regressions"));
    var regDay = DayRange.Create("2026-06-15", "UTC");
    var rFrom = regDay.From;
    long rNow = rFrom;
    SegmentStreamWriter RegWriter(StreamSchema schema) => new(regStore.Root, schema, "fixture", clockUtcMs: () => rNow);
    long RSet(SegmentRound r, string table, string key, params (string, object?)[] values) =>
        r.WriteState(table, key, "set", rNow, null, Fields(values));
    long Visit(SegmentRound r, string profile, string id, string transition) =>
        r.WriteEvent("visit", rNow, Fields(("browser", "chrome"), ("profile_id", profile), ("visit_id", id),
            ("url", "https://cross.test"), ("visited_at", rFrom), ("is_local", 1), ("transition", transition)));
    const string downloadKey = "chrome/p1/42";

    // P1-1: reconciliation_changed followed by diff-only title update retains focused tab;
    // P1-2: clock rollback unfocus revokes earlier focus instead of resurrecting it.
    using (var d = RegWriter(DesktopSchema.For(platform)))
    {
        d.Run(r =>
        {
            RSet(r, "process", "p", ("app_name", "Chrome"), ("app_id", chromeId));
            RSet(r, "window", "w", ("process", "p"), ("title", "Chrome"));
            RSet(r, "focus", "", ("process", "p"), ("window", "w"));
            RSet(r, "system", "", ("afk_state", "active"), ("locked", 1));
            return r.WriteChannel(rFrom, "screen_lock", available: 1);
        });
        // P1-5: screen_lock channel outage terminates stale locked=1 so [rFrom+50, rFrom+200) is active.
        rNow = rFrom + 50;
        d.Run(r => r.WriteChannel(rNow, "screen_lock", available: 0, reason: "lost"));
        rNow = rFrom + 200;
        d.Stop();
    }
    rNow = rFrom;
    using (var b = RegWriter(BrowserSchema.Schema))
    {
        b.Run(r =>
        {
            var obs = RSet(r, "browser", "b", ("focused_window", "w"));
            r.WriteState("window", "w", "set", rNow, null, Fields(("active_tab", "t")), obsSeq: obs);
            r.WriteState("tab", "t", "set", rNow, null, Fields(("url", "https://r.test"), ("title", "Title A")), obsSeq: obs);
            Visit(r, "p1", "1", "link");
            Visit(r, "p1", "2", "reload");
            Visit(r, "p2", "1", "link");
            Visit(r, "p1", "", "link");
            RSet(r, "page", "pg", ("browser", "chrome"), ("profile_id", "p1"), ("url", "https://cross.test"), ("title", "Old"));
            RSet(r, "download", downloadKey, ("started_at", rFrom), ("state", "in_progress"), ("local_path", "/partial"));
            return RSet(r, "download", "dl", ("url", "https://dl.old"), ("local_path", "/old"), ("started_at", rNow));
        });
        rNow = rFrom + 30;
        b.Run(r =>
        {
            // Diff-only snapshot after reconciliation_changed: ONLY tab.title changes (browser & window unchanged).
            RSet(r, "tab", "t", ("title", "Title B"));
            r.WriteCoverage("tabs", "snapshot", rFrom + 10, rFrom + 30, "reconciliation_changed");
            return r.WriteCoverage("tabs", "snapshot", rFrom + 30, rFrom + 30, "complete");
        });
        // Clock rollback: seq@60 title C, then rollback to t=45 unfocus -> [45, 200) must have NO tab.
        rNow = rFrom + 60;
        b.Run(r => RSet(r, "tab", "t", ("title", "Title C")));
        rNow = rFrom + 45;
        b.Run(r => RSet(r, "browser", "b", ("focused_window", "")));
        // Download field becoming unknown clears stale local_path.
        rNow = rFrom + 70;
        b.Run(r => r.WriteState("download", "dl", "set", rNow, null, null, unknownFields: ["local_path"]));
        rNow = rFrom + 200;
        b.Stop();
    }
    // A fresh stream backfills the same visit and download.
    File.Delete(regStore.SegmentPointerFile("facts", "browser"));
    rNow = rFrom + 100;
    using (var b2 = RegWriter(BrowserSchema.Schema))
        b2.Run(r =>
        {
            r.WriteState("download", "dl", "set", rFrom + 65, null,
                Fields(("started_at", rFrom), ("url", "https://dl.old"), ("local_path", "/old")));
            Visit(r, "p1", "1", "link");
            Visit(r, "p1", "1", "typed");
            Visit(r, "p1", "", "link");
            RSet(r, "page", "pg", ("browser", "chrome"), ("profile_id", "p1"), ("url", "https://cross.test"), ("title", "Cross Stream Title"));
            RSet(r, "download", downloadKey, ("started_at", rFrom), ("url", "original"));
            RSet(r, "download", downloadKey, ("state", "complete"), ("final_url", "redirect"), ("local_path", "/complete"));
            r.WriteState("download", downloadKey, "gone", rNow, null);
            return RSet(r, "download", downloadKey, ("started_at", rFrom + 1), ("state", "in_progress"));
        });

    // P1-11 & P2 Agents: cross-stream Claude/Codex prompt dedup, empty custom_title fallback,
    // Antigravity deleted conversation lineage + malformed workspace_uris + next-day sparse step revision.
    rNow = rFrom;
    using (var c1 = RegWriter(ClaudeSchema.Schema))
        c1.Run(r =>
        {
            RSet(r, "session", "cs", ("ai_title", "AI Fallback"), ("custom_title", ""));
            return r.WriteEvent("event", rNow, Fields(("session", "cs"), ("uuid", "u1"), ("row_type", "user"),
                ("prompt_source", "human"), ("created_at", rNow), ("is_sidechain", 0)));
        });
    File.Delete(regStore.SegmentPointerFile("facts", "claude"));
    using (var c2 = RegWriter(ClaudeSchema.Schema))
        c2.Run(r => r.WriteEvent("event", rNow, Fields(("session", "cs"), ("uuid", "u1"), ("row_type", "user"),
            ("prompt_source", "human"), ("created_at", rNow), ("is_sidechain", 0))));
    using (var cx1 = RegWriter(CodexSchema.Schema))
        cx1.Run(r => r.WriteEvent("item", rNow, Fields(("thread", "tx"), ("kind", "item"), ("item_id", "m1"),
            ("item_type", "UserMessage"), ("completed_at", rNow))));
    File.Delete(regStore.SegmentPointerFile("facts", "codex"));
    using (var cx2 = RegWriter(CodexSchema.Schema))
        cx2.Run(r => r.WriteEvent("item", rNow, Fields(("thread", "tx"), ("kind", "item"), ("item_id", "m1"),
            ("item_type", "UserMessage"), ("completed_at", rNow))));
    using (var ag2 = RegWriter(AntigravitySchema.Schema))
    {
        ag2.Run(r =>
        {
            RSet(r, "conversation", "root-ag", ("title", "Root AG"), ("workspace_uris", "not-valid-json"));
            RSet(r, "conversation", "child-ag", ("parent_conversation", "root-ag"), ("title", "Child AG"));
            return RSet(r, "step", "child-ag/1", ("conversation", "child-ag"), ("step_index", 1), ("step_type", "USER_INPUT"), ("created_at", rFrom));
        });
        // Next month: conversation summary deleted (gone) and sparse step revision omitting created_at.
        rNow = DateTimeOffset.Parse("2026-07-02T00:00:00Z").ToUnixTimeMilliseconds();
        ag2.Run(r =>
        {
            r.WriteState("conversation", "child-ag", "gone", rNow, "poll");
            return RSet(r, "step", "child-ag/1", ("step_type", "USER_INPUT"), ("status", "DONE"));
        });
    }

    using var regOut = new StringWriter();
    var regCmd = Commands.Create(null, regOut);
    Equal(0, await regCmd.Parse(["day", "--store", regStore.Root, "--date", "2026-06-15", "--time-zone", "UTC"])
        .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }), "regression day 1");
    using (var rDoc = JsonDocument.Parse(regOut.ToString()))
    {
        var dev = Rows(rDoc.RootElement, "devices").Single();
        Equal(150L, dev.GetProperty("summary").GetProperty("active_ms").GetInt64(), "screen_lock outage terminates stale lock");
        var attn = Rows(dev, "attention");
        Equal("Title B", attn.Single(a => At(a, "start") <= rFrom + 35 && At(a, "end") > rFrom + 35)
            .GetProperty("tab").GetProperty("title").GetString(), "reconciliation_changed retains unchanged browser/window after diff-only title update");
        Check(attn.Single(a => At(a, "start") <= rFrom + 50 && At(a, "end") > rFrom + 50)
            .GetProperty("tab").ValueKind == JsonValueKind.Null, "clock rollback unfocus overrides earlier focus");
        var visits = Rows(dev, "visits");
        Equal(5, visits.Length, "backfilled visits deduplicate by profile and visit ID, preserving visits without IDs");
        Equal("Cross Stream Title", Text(visits.Single(v => Text(v, "transition") == "typed"), "title"), "latest visit observation and page title");
        Equal("Cross Stream Title", Text(visits.Single(v => Text(v, "transition") == "reload"), "title"), "older stream visit resolves device-wide title");
        Equal(1, visits.Count(v => Text(v, "title") == null), "same visit ID in a different profile stays separate");
        var downloads = Rows(dev, "downloads");
        Equal(3, downloads.Length, "backfilled downloads deduplicate by key and start");
        var completed = downloads.Single(d => Text(d, "state") == "complete");
        Check(Text(completed, "url") == "redirect" && Text(completed, "path") == "/complete", "erased backfilled download retains latest folded state");
        Equal(rFrom + 1, At(downloads.Single(d => Text(d, "state") == "in_progress"), "start"), "reused download key retains distinct start");
        Check(downloads.Single(d => Text(d, "url") == "https://dl.old").GetProperty("path").ValueKind == JsonValueKind.Null,
            "latest unknown path clears stale values in both streams");
        var sMap = Rows(dev, "agent_sessions").ToDictionary(a => Text(a, "source")!);
        Check(Text(sMap["claude"], "title") == "AI Fallback" && sMap["claude"].GetProperty("prompts").GetInt32() == 1,
            "Claude empty custom_title fallback and cross-stream uuid dedup");
        Check(sMap["codex"].GetProperty("prompts").GetInt32() == 1, "Codex cross-stream item_id dedup");
        Check(Text(sMap["antigravity"], "id") == "root-ag" && Text(sMap["antigravity"], "title") == "Root AG" &&
            sMap["antigravity"].GetProperty("cwd").ValueKind == JsonValueKind.Null &&
            sMap["antigravity"].GetProperty("subagents").GetInt32() == 1,
            "Antigravity deleted conversation preserves lineage and tolerates invalid workspace_uris");
    }
    // Next month day 2: sparse step revision omitting created_at must NOT recount Day 1's prompt.
    regOut.GetStringBuilder().Clear();
    Equal(0, await regCmd.Parse(["day", "--store", regStore.Root, "--date", "2026-07-02", "--time-zone", "UTC"])
        .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }), "regression day 2");
    using (var rDoc2 = JsonDocument.Parse(regOut.ToString()))
    {
        var agSession = Rows(Rows(rDoc2.RootElement, "devices").Single(), "agent_sessions").Single(a => Text(a, "source") == "antigravity");
        Equal(0, agSession.GetProperty("prompts").GetInt32(), "next-month sparse step revision does not recount earlier prompt");
    }

    // P1-3: Missing middle segment (1, 3 with 2 deleted) reports missing segment and uses seg 3 carry instead of seg 1 stale value.
    var gapStore = new Store(Path.Combine(temp.FullName, "gap-store"));
    long gNow = DateTimeOffset.Parse("2026-01-15T00:00:00Z").ToUnixTimeMilliseconds();
    string gapStreamId;
    using (var gw = new SegmentStreamWriter(gapStore.Root, DesktopSchema.For(platform), "fixture", clockUtcMs: () => gNow))
    {
        gapStreamId = gw.StreamId;
        gw.Run(r =>
        {
            r.WriteState("process", "pA", "set", gNow, null, Fields(("app_name", "AppA"), ("app_id", "a")));
            r.WriteState("process", "pB", "set", gNow, null, Fields(("app_name", "AppB"), ("app_id", "b")));
            r.WriteState("focus", "", "set", gNow, null, Fields(("process", "pA")));
            return r.WriteState("system", "", "set", gNow, null, Fields(("afk_state", "active")));
        });
        gNow = DateTimeOffset.Parse("2026-02-15T00:00:00Z").ToUnixTimeMilliseconds();
        gw.Run(r => r.WriteState("focus", "", "set", gNow, null, Fields(("process", "pB"))));
        gNow = DateTimeOffset.Parse("2026-03-15T00:00:00Z").ToUnixTimeMilliseconds();
        gw.Run(r => r.WriteCoverage("foreground", "run", gNow, gNow, "tick"));
        gNow += 100;
        gw.Stop();
    }
    var gapSegs = gapStore.LatestSegments("facts", platform, gapStreamId);
    Equal(3, gapSegs.Count, "3 monthly segments created");
    Store.SetReadOnly(gapSegs[1].Path, false);
    File.Delete(gapSegs[1].Path);
    using var gapOut = new StringWriter();
    Equal(0, await Commands.Create(null, gapOut).Parse(["day", "--store", gapStore.Root, "--date", "2026-03-15", "--time-zone", "UTC"])
        .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }), "missing middle segment day query");
    using (var gDoc = JsonDocument.Parse(gapOut.ToString()))
    {
        var dev = Rows(gDoc.RootElement, "devices").Single();
        var missing = Rows(dev, "databases").Single().GetProperty("missing").EnumerateArray().Select(e => e.GetString()).ToArray();
        Check(missing.SequenceEqual(["segment 000002"]), "missing segment reported");
        Check(Rows(dev, "attention").All(a => Text(a, "app") == "AppB"), "post-gap carry restores AppB instead of bleeding seg 1 AppA");
    }

    // P1-4: Earlier segment with mismatched host identity is refused.
    Store.SetReadOnly(gapSegs[0].Path, false);
    using (var badHost = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = gapSegs[0].Path, Pooling = false }.ToString()))
    {
        badHost.Open();
        using var cmd = badHost.CreateCommand();
        cmd.CommandText = "UPDATE _segment SET hardware_uuid='foreign-injected'";
        cmd.ExecuteNonQuery();
    }
    try
    {
        await Commands.Create(null, TextWriter.Null).Parse(["day", "--store", gapStore.Root, "--date", "2026-03-15", "--time-zone", "UTC"])
            .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
        throw new Exception("accepted mismatched host identity in earlier segment");
    }
    catch (InvalidDataException) { }

    Console.WriteLine("PASS: v6 daily presence, attention, browser history, titles, agent sessions and all Slice 3A regressions");

    long Set(SegmentRound r, string table, string key, params (string, object?)[] values) =>
        r.WriteState(table, key, "set", now, null, Fields(values));
}
finally
{
    foreach (var file in temp.EnumerateFiles("*.sqlite", SearchOption.AllDirectories))
        if (file.IsReadOnly) Store.SetReadOnly(file.FullName, false);
    temp.Delete(true);
}

static Dictionary<string, object?> Fields(params (string Name, object? Value)[] fields) => fields.ToDictionary(p => p.Name, p => p.Value);
static JsonElement[] Rows(JsonElement row, string field) => row.GetProperty(field).EnumerateArray().ToArray();
static string? Text(JsonElement row, string field) => row.GetProperty(field).GetString();
static long At(JsonElement row, string field) => DateTimeOffset.Parse(Text(row, field)!, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static void Equal<T>(T expected, T actual, string message) => Check(Equals(expected, actual), $"{message}: expected {expected}, got {actual}");
