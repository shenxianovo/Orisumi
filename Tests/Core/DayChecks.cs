using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Query;

internal static class DayChecks
{
    internal static async Task Run()
    {
        Check(Intervals.Union([(7, 10), (1, 3), (3, 5), (2, 4), (8, 9)]).SequenceEqual([(1L, 5L), (7L, 10L)]),
            "union merges overlap and adjacency, keeping gaps");
        var day = DayRange.Create("2026-11-01", "America/New_York");
        Equal(25 * 3_600_000L, day.To - day.From, "fall-back date is 25 hours");
        Equal("2026-11-01T00:00:00-04:00", day.Format(day.From), "offset before fall-back");
        Equal("2026-11-02T00:00:00-05:00", day.Format(day.To), "offset after fall-back");
        var spring = DayRange.Create("2026-03-08", "America/New_York");
        Equal(23 * 3_600_000L, spring.To - spring.From, "spring-forward date is 23 hours");

        var today = DayRange.Create(null, "UTC");
        Check(DayRange.Create(null, null).Zone.HasIanaId, "local query zone uses its IANA identifier");
        Check(today.To <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() && today.To > today.From, "today ends now, not at midnight");
        var capped = QueryRange.Parse("2026-01-01", "2099-01-01T12:00:00Z", "UTC");
        Check(capped.To <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() && capped.To > today.From, "future instant ends now");
        try { QueryRange.Parse("2026-03-01T13:00", "2026-03-02", "UTC"); throw new Exception("accepted offsetless time"); }
        catch (ArgumentException) { }
        try { DayRange.Create("2026-03-01T13:00Z", "UTC"); throw new Exception("accepted timestamp as day"); }
        catch (ArgumentException) { }
        var sameMs = QueryRange.Parse("2026-12-02T23:59:59.9999Z", "2026-12-02", "UTC");
        Check(sameMs.From == sameMs.To, "bounds within one millisecond are valid and empty");
        try { QueryRange.Parse("2026-12-02T12:00:00.0009Z", "2026-12-02T12:00:00.0001Z", "UTC"); throw new Exception("accepted reversed sub-millisecond bounds"); }
        catch (ArgumentException) { }
        // Windows time zone data changes Samoa's offset at the year boundary, so 2011-12-30 is not skipped there.
        if (!OperatingSystem.IsWindows())
        {
            var skipped = QueryRange.Parse("2011-12-30", "2011-12-30", "Pacific/Apia");
            Check(skipped.From == skipped.To, "a skipped date is an empty range, not an error");
        }
        var terminal = new AppInfo("Terminal", "com.apple.Terminal");
        var titleTotals = DayDevice.TitleTotals([
            new(0, 40_000, new(terminal, "a", null), 40_000),
            new(40_000, 41_000, new(terminal, null, null), 0),
            new(41_000, 71_000, new(terminal, "a", null), 10_000),
            new(71_000, 80_000, new(terminal, "b", null), 9_000),
        ], 60_000).ToArray();
        Check(titleTotals is [{ Title: "a", Foreground: 70_000, Active: 50_000 }], "title totals add separate segments and drop short titles");

        var skippedMidnight = DayRange.Create("2024-03-10", "America/Havana");
        Equal("2024-03-10T01:00:00-04:00", skippedMidnight.Format(skippedMidnight.From), "skipped midnight starts at first valid local time");

        var temp = Directory.CreateTempSubdirectory("orisumi-day-");
        try
        {
            var store = new Store(temp.FullName);
            var from = day.From;
            var now = from - 86_400_000;
            var siteStore = new Store(Path.Combine(temp.FullName, "local-sites"));
            using (var x = new SegmentStreamWriter(siteStore.Root, XSchema.Schema, "fixture", clockUtcMs: () => from))
                x.Run(r => r.WriteEvent("action", from + 1, Fields(("account", "7"), ("action", "like"), ("post_id", "10"))));
            using (var b = new SegmentStreamWriter(siteStore.Root, BilibiliSchema.Schema, "fixture", clockUtcMs: () => from))
                b.Run(r => r.WriteEvent("playback", from + 5, Fields(("account", "7"), ("play_id", "v"), ("browser_session", "s"),
                    ("tab_id", 1), ("started_at", from + 2), ("ended_at", from + 5), ("from_ms", 0), ("to_ms", 3),
                    ("rate", 1.0), ("muted", 0), ("visible", 1), ("end", "pause"))));
            var siteDay = DayQuery.Read(siteStore, day);
            var siteHost = siteDay.Devices.Single();
            Check(siteDay.Accounts.Count == 0 && siteHost.Rows.Count == 0 &&
                siteHost.Activities["bilibili"]["playback"] == 1 && siteHost.Activities["x"]["like"] == 1,
                "direct site evidence belongs only to the recording device");
            var localSiteEvents = EventQuery.Read(siteStore, day, [], ["action", "playback"], null).ToArray();
            Check(localSiteEvents.Length == 2 && localSiteEvents.All(e => e.Device == siteHost.Key && e.ObservedBy.Single().Ref == e.Ref),
                "playback and confirmed action without request time keep the local host");
            var phoneStore = PhoneChecks(temp.FullName, day);
            var phoneDay = (await Lines(phoneStore, "overview", "--from", "2026-11-01", "--to", "2026-11-01", "--time-zone", "America/New_York")).Single();
            Equal(1, phoneDay.GetProperty("phone").GetProperty("touches").GetInt32(), "overview counts phone touches");
            foreach (var name in new[] { "on", "quiet" })
            {
                var result = (await Lines(new Store(Path.Combine(temp.FullName, name)), "overview", "--from", "2026-11-01",
                    "--to", "2026-11-01", "--time-zone", "America/New_York")).Single().GetProperty("phone");
                var touches = result.GetProperty("touches");
                Check(name == "on" ? touches.ValueKind == JsonValueKind.Null : touches.GetInt64() == 0,
                    "touches distinguish absent coverage from an observed zero");
            }
            var siteOverview = (await Lines(siteStore, "overview", "--from", "2026-11-01", "--to", "2026-11-01",
                "--time-zone", "America/New_York")).Single();
            Check(siteOverview.GetProperty("activities").GetProperty("bilibili").GetProperty("playback").GetInt32() == 1 &&
                !siteOverview.TryGetProperty("rows", out _), "a device with only activities still has a dated overview");
            SegmentStreamWriter Writer(StreamSchema schema) => new(store.Root, schema, "fixture", clockUtcMs: () => now);

            using (var statements = Writer(StatementsSchema.Schema))
                statements.Run(r => r.WriteState("statement", "rule/titles", "set", now, "cli", Fields(("kind", "title_rules"), ("body_json", """
                    {"rules":[{"field":"window_title","pattern":" #[0-9]+$","replacement":""},{"field":"tab_title","pattern":"[0-9]+","replacement":"N"}]}
                    """))));
            var platform = HostIdentity.Read().Platform;
            var chromeId = platform == "windows" ? "chrome.exe" : "com.google.Chrome";
            string wakeTitle = "";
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
                desktop.Run(r =>
                {
                    var seq = Set(r, "window", "w", ("title", "Document #2"));
                    wakeTitle = $"{platform}/{desktop.StreamId}/{seq}";
                    return Set(r, "system", "", ("asleep", 1));
                });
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
                    var obs = Set(r, "browser", "b", ("browser", "chrome"), ("focused_window", "w"));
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
                    // Logs without promptSource: plain text is typed; a slash command is not a prompt.
                    foreach (var (uuid, text) in new[] { ("legacy", "typed long ago"), ("command", "<command-name>/model</command-name>") })
                        r.WriteEvent("event", now, Fields(("session", "c"), ("uuid", uuid), ("row_type", "user"), ("block_type", "text"), ("entrypoint", "cli"),
                            ("content", TranscriptSegments.TextPart(text)), ("created_at", now), ("is_sidechain", 0)));
                    return r.WriteEvent("event", now, Fields(("session", "c"), ("uuid", "1"), ("row_type", "user"),
                        ("block_type", "text"), ("prompt_source", "human"), ("cwd", "/c"), ("git_branch", "main"), ("created_at", now), ("is_sidechain", 0),
                        ("content", """{"parts":[{"type":"text","text":"hello"}]}""")));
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
            // Cancel after opening the connection. A long SQL statement must stop before it yields its first row.
            using (var stop = new CancellationTokenSource())
            {
                try
                {
                    QueryExecution.Run(stop.Token, () =>
                    {
                        using var db = SegmentDb.Open(winPath);
                        using var command = db.CreateCommand();
                        command.CommandText = """
                            WITH RECURSIVE seq(n) AS (VALUES(0) UNION ALL SELECT n+1 FROM seq WHERE n<100000)
                            SELECT sum(n) FROM seq
                            """;
                        stop.Cancel();
                        command.ExecuteScalar();
                    });
                    throw new Exception("cancelled SQL completed");
                }
                catch (OperationCanceledException error) when (error.InnerException is SqliteException { SqliteErrorCode: 9 }) { }
            }
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = winPath, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """UPDATE _segment SET platform='windows',hardware_uuid='win-fixture'; UPDATE _runs SET host_json='{"hostName":"Windows fixture"}'""";
                cmd.ExecuteNonQuery();
            }

            // The observation time of this unregistered source determines its day, even when other times differ.
            now = DateTimeOffset.Parse("2026-11-29T12:00:00Z").ToUnixTimeMilliseconds();
            using (var vr = Writer(VRChatSchema.Schema with { Source = "snapshot" }))
            {
                vr.Run(r =>
                {
                    r.WriteState("launch", "v", "set", from, null, Fields(("started_at", from - 100)));
                    return r.WriteEvent("event", from + 1, Fields(("launch", "v"), ("line", 1), ("kind", "join"), ("logged_at", now)));
                });
                now += 3 * 86_400_000L;
                vr.Run(r => Set(r, "source_file", "v", ("kind", "closed")));
                Equal(2, store.LatestSegments("facts", "snapshot", vr.StreamId).Count, "rollover for generic reader");
            }

            async Task<JsonElement[]> Lines(Store target, params string[] args)
            {
                using var buffer = new StringWriter();
                var result = await Commands.Create(null, buffer).Parse(["--store", target.Root, .. args])
                    .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
                Equal(0, result, args[0]);
                return buffer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonElement.Parse(line)).ToArray();
            }

            using var output = new StringWriter();
            var command = Commands.Create(null, output);
            Equal(0, await command.Parse(["day", "--store", store.Root, "--date", "2026-11-01", "--time-zone", "America/New_York"])
                .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }), "day succeeds");
            using var doc = JsonDocument.Parse(output.ToString());
            var devices = Rows(doc.RootElement, "devices");
            var win = devices.Single(d => Text(d, "device_name") == "Windows fixture");
            var winApp = Rows(win, "attention").Single();
            Check(Text(winApp, "app") == "Chrome.EXE" && Text(winApp, "app_id") == "chrome.exe", "Windows executable fallback");
            var localDevice = devices.Single(d => Rows(d, "streams").Any(row => Text(row, "source") == "claude"));
            Check(localDevice.GetProperty("this_host").GetBoolean(), "local streams match this host");
            Check(Rows(localDevice, "streams").All(d => d.GetProperty("missing").GetArrayLength() == 0 && Store.IsStreamId(Text(d, "stream"))),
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
            Check(Text(visit, "title") == "Old" && !visit.TryGetProperty("title_observed_at", out _) && Text(visit, "transition") == "typed", "local visit keeps page title at observation");
            var download = Rows(localDevice, "downloads").Single();
            Check(Text(download, "url") == "redirect" && Text(download, "state") == "complete" && Text(download, "path") == "/tmp/file",
                "erased download retains its final metadata");
            var sessions = Rows(localDevice, "agent_sessions").ToDictionary(a => Text(a, "source")!);
            Check(Text(sessions["claude"], "title") == "Task" && Text(sessions["claude"], "cwd") == "/c" && sessions["claude"].GetProperty("prompts").GetInt32() == 2,
                "Claude prompt and metadata");
            Check(Text(sessions["codex"], "id") == "parent" && Text(sessions["codex"], "title") == "Parent" &&
                Text(sessions["codex"], "git_branch") == "dev" && sessions["codex"].GetProperty("subagents").GetInt32() == 1, "cross-stream ancestor");
            Check(Text(sessions["antigravity"], "cwd") == "/tmp/my workspace" && sessions["antigravity"].GetProperty("prompts").GetInt32() == 1 &&
                At(sessions["antigravity"], "end") == from + 45, "Antigravity workspace and sparse step revisions");

            var deviceKey = Text(localDevice, "device");
            Check(deviceKey!.StartsWith(platform + ":") && Text(localDevice, "device_name") == HostIdentity.Read().HostName &&
                !localDevice.TryGetProperty("name", out _), "day device key and observed name");
            var generic = localDevice.GetProperty("rows").GetProperty("snapshot");
            Check(generic.GetProperty("launch").GetInt32() == 1 && generic.GetProperty("event").GetInt32() == 1 &&
                generic.EnumerateObject().Count() == 2, "day counts each non-carry row once by table");

            Check(Text(visit, "browser") == "chrome" && Text(visit, "profile_id") == "a", "visit browser identity");
            var refs = new[] { Text(visit, "ref"), Text(download, "ref"), Text(attention[0], "ref"), Text(attention[1], "ref"),
                Text(sessions["codex"], "first_ref"), Text(sessions["antigravity"], "first_ref"), Text(sessions["antigravity"], "last_ref") };
            var shown = await Lines(store, ["show", .. refs.Select(r => r!)]);
            Check(shown.Select(row => Text(row, "ref")).SequenceEqual(refs), "show resolves each reference");
            Check(shown.All(row => Text(row, "device") == deviceKey && Text(row, "device_name") == Text(localDevice, "device_name")),
                "show uses the same device key and name as day");
            Equal("visit,download,tab,focus,item,step,step", string.Join(',', shown.Select(row => Text(row, "kind"))),
                "show resolves every entry to its original kind");
            var raw = shown.Select(row => row.GetProperty("row")).ToArray();
            Check(Text(raw[0], "visit_id") == "1" && Text(raw[1], "url") == "original" && Text(raw[2], "title") == "Page 1" &&
                Text(raw[3], "process") == "p" && Text(raw[4], "thread") == "child" && raw[5].GetProperty("created_at").GetInt64() == from &&
                Text(raw[6], "status") == "DONE", "visit, initial download, active tab and window, child and sparse revision references");
            Equal(wakeTitle, Text(attention[^1], "ref"), "wake-up uses the latest effective title even if its value is unchanged");
            Equal("Document #2", Text((await Lines(store, "show", wakeTitle)).Single().GetProperty("row"), "title"), "raw window title");

            string[] dates = ["--from", "2026-11-01", "--to", "2026-11-01", "--time-zone", "America/New_York"];
            var events = await Lines(store, ["events", .. dates]);
            var messages = await Lines(store, ["said", .. dates, "--replies"]);
            Check(events.SequenceEqual(events.OrderBy(e => At(e, "at")).ThenBy(e => Text(e, "device"), StringComparer.Ordinal)
                .ThenBy(e => Text(e, "source"), StringComparer.Ordinal)
                .ThenBy(e => e.TryGetProperty("ref", out var address) ? address.GetString() : null, StringComparer.Ordinal)),
                "events order including ties");
            foreach (var device in devices)
            {
                var local = events.Where(e => Text(e, "device") == Text(device, "device")).ToArray();
                Check(local.All(e => Text(e, "device_name") == Text(device, "device_name")), "events device identity");
                foreach (var (kind, list) in new[] { ("presence", "presence"), ("attention", "attention"), ("visit", "visits"),
                    ("download", "downloads"), ("session", "agent_sessions") })
                {
                    var entries = local.Where(e => Text(e, "kind") == kind).ToArray();
                    Equal(Rows(device, list).Length, entries.Length, "events/day " + kind);
                    if (kind == "presence") continue;
                    var field = kind == "session" ? "first_ref" : "ref";
                    Check(entries.Select(e => Text(e, "ref")).Order().SequenceEqual(Rows(device, list).Select(d => Text(d, field)).Order()),
                        "events/day same refs " + kind);
                }
                Check(local.Where(e => Text(e, "kind") == "message").Select(e => Text(e, "ref"))
                    .SequenceEqual(messages.Where(m => Text(m, "device") == Text(device, "device")).Select(m => Text(m, "ref"))),
                    "events/said same messages per device");
            }
            var visitData = events.Single(e => Text(e, "kind") == "visit").GetProperty("data");
            Check(Text(visitData, "title") == "Old" && !visitData.TryGetProperty("title_observed_at", out _), "same-time page title");
            var localEvents = events.Where(e => Text(e, "device") == deviceKey).ToArray();
            Check(localEvents.Where(e => Text(e, "kind") == "presence").All(e =>
                e.TryGetProperty("ref", out _) == (Text(e, "summary") != "unobserved")), "only observed presence has a ref");
            var addressed = localEvents.Where(e => e.TryGetProperty("ref", out _)).ToArray();
            var originals = await Lines(store, ["show", .. addressed.Select(e => Text(e, "ref")!)]);
            foreach (var (entry, original) in addressed.Zip(originals))
            {
                var table = Text(original, "kind");
                var row = original.GetProperty("row");
                var kind = Text(entry, "kind");
                Equal(Text(entry, "ref"), Text(original, "ref"), "show returned the requested row");
                Check(kind switch
                {
                    "presence" => table == "system",
                    "attention" => table is "focus" or "window" or "tab",
                    "message" or "session" => table == (Text(entry, "source") switch
                        { "claude" => "event", "codex" => "item", _ => "step" }),
                    _ => kind == table
                }, "correct underlying event kind " + kind);
                var observed = row.GetProperty("at").GetInt64();
                Equal(observed > At(entry, "at") + 300_000, entry.TryGetProperty("observed_at", out _), "backfill only");
                if (entry.TryGetProperty("observed_at", out _)) Equal(observed, At(entry, "observed_at"), "original observation");
            }
            Equal("file", Text(localEvents.Single(e => Text(e, "kind") == "download"), "summary"), "download filename");
            var launches = localEvents.Where(e => Text(e, "source") == "snapshot").ToArray();
            Check(launches.Select(e => Text(e, "kind")).SequenceEqual(["launch", "event"]) &&
                At(launches[0], "at") == from && At(launches[1], "at") == from + 1 &&
                Text(launches[1], "summary") == "v · join", "generic observation time, no carry, text in column order");
            var fields = launches[0].GetProperty("data");
            Check(Text(fields, "started_at") == day.Format(from - 100) && Text(fields, "key") == "v" &&
                !fields.EnumerateObject().Any(p => p.Name is "seq" or "at" or "op" or "unknown"), "generic data columns");

            var midnight = (await Lines(store, "events", "--source", platform, "--from", day.Format(from - 10),
                "--to", day.Format(from + 50), "--time-zone", "America/New_York")).Where(e => Text(e, "device") == deviceKey).ToArray();
            var joined = midnight.Single(e => Text(e, "kind") == "presence");
            Check(At(joined, "at") == from - 10 && At(joined, "end") == from + 50, "clip and join presence across local midnight");
            // The tab gains focus exactly at midnight, so attention splits there; it must match the unfiltered query.
            var unfiltered = (await Lines(store, "events", "--kind", "attention", "--from", day.Format(from - 10),
                "--to", day.Format(from + 50), "--time-zone", "America/New_York")).Where(e => Text(e, "device") == deviceKey);
            Check(midnight.Where(e => Text(e, "kind") == "attention").Select(e => e.GetRawText())
                .SequenceEqual(unfiltered.Select(e => e.GetRawText())) &&
                midnight.Any(e => Text(e, "kind") == "attention" && e.GetProperty("data").GetProperty("tab").ValueKind == JsonValueKind.Object) &&
                midnight.All(e => Text(e, "source") == platform), "desktop attention reads Chrome tabs without emitting browser entries");
            var exact = await Lines(store, "events", "--from", day.Format(from + 1), "--to", day.Format(from + 10),
                "--source", "browser", "--source", "snapshot");
            Check(exact.Length == 1 && Text(exact[0], "kind") == "event" && !exact[0].TryGetProperty("end", out _),
                "point at inclusive lower bound, excludes earlier visits and downloads");
            var nested = await Lines(store, ["events", .. dates, "--kind", "attention", "--match", "EXAMPLE.TEST"]);
            Check(nested.Length > 0 && nested.All(e => Text(e, "summary") == "Chrome — Document — Page N" &&
                Text(e.GetProperty("data").GetProperty("tab"), "url") == "https://example.test"), "find nested tab URL");
            var inventory = (await Lines(store, "overview", "--time-zone", "America/New_York")).Single();
            var home = Rows(inventory, "devices").Single(d => Text(d, "device") == deviceKey);
            Check(Text(home, "device_name") == Text(localDevice, "device_name") && home.GetProperty("this_host").GetBoolean(), "inventory identity");
            var snapshotSource = Rows(home, "sources").Single(s => Text(s, "source") == "snapshot");
            var launch = Rows(snapshotSource, "kinds").Single(k => Text(k, "kind") == "launch");
            var times = Rows(launch, "times").ToDictionary(t => Text(t, "field")!);
            Check(snapshotSource.GetProperty("streams").GetInt32() == 1 && snapshotSource.GetProperty("segments").GetInt32() == 2 &&
                launch.GetProperty("rows").GetInt32() == 1 && times.Count == 2 && At(times["started_at"], "min") == from - 100 &&
                At(times["at"], "max") == from, "inventory skips carry and null axes");
            var clipped = await Lines(store, "overview", "--time-zone", "America/New_York",
                "--from", "2026-11-01T00:00:00.001-04:00", "--to", "2026-11-01T04:00:00.045Z");
            var partial = clipped.Single(d => Text(d, "device") == deviceKey);
            Check(At(partial, "from") == from + 1 && At(partial, "to") == from + 45 &&
                partial.GetProperty("desktop").GetProperty("active_ms").GetInt64() == 44 &&
                partial.GetProperty("rows").GetProperty("snapshot").GetProperty("event").GetInt32() == 1 &&
                !partial.TryGetProperty("agents", out _) && !partial.TryGetProperty("browser", out _), "exact interval and empty blocks");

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
            void TiedCopies(SegmentRound r)
            {
                r.WriteEvent("visit", rFrom, Fields(("browser", "chrome"), ("profile_id", "p1"), ("visit_id", "tie"),
                    ("url", "https://cross.test"), ("visited_at", rFrom), ("is_local", 1), ("transition", "tie")));
                r.WriteState("download", "tie", "set", rFrom, null, Fields(("started_at", rFrom), ("url", "tie")));
            }
            const string downloadKey = "chrome/p1/42";

            // P1-1: reconciliation_changed followed by diff-only title update retains focused tab;
            // P1-2: clock rollback unfocus revokes earlier focus instead of resurrecting it.
            rNow = rFrom - 70;
            using (var d = RegWriter(DesktopSchema.For(platform)))
            {
                for (var i = 0; i < 7; i++, rNow += 10)
                {
                    d.Run(r =>
                    {
                        RSet(r, "process", $"old{i}", ("app_name", $"Previous {i}"), ("app_id", $"old{i}"));
                        RSet(r, "focus", "", ("process", $"old{i}"));
                        return RSet(r, "system", "", ("afk_state", "active"));
                    });
                }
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
                rNow = rFrom + 150;
                d.Run(r =>
                {
                    r.WriteEvent("key_press", rNow, Fields(("code", 1), ("mods", 0)));
                    r.WriteEvent("mouse_press", rNow, Fields(("button", 0)));
                    // A table the desktop reader does not read.
                    RSet(r, "audio_session", "a", ("launched_at", rFrom + 100), ("app_name", "Player"));
                    RSet(r, "process", "other", ("app_name", "Other"), ("app_id", "other"));
                    return RSet(r, "focus", "", ("process", "other"));
                });
                rNow = rFrom + 200;
                d.Stop();
            }
            rNow = rFrom;
            string firstBookmark = "";
            using (var b = RegWriter(BrowserSchema.Schema))
            {
                b.Run(r =>
                {
                    var obs = RSet(r, "browser", "b", ("browser", "chrome"), ("focused_window", "w"));
                    r.WriteState("window", "w", "set", rNow, null, Fields(("active_tab", "t")), obsSeq: obs);
                    r.WriteState("tab", "t", "set", rNow, null, Fields(("url", "https://r.test"), ("title", "Title A")), obsSeq: obs);
                    TiedCopies(r);
                    var bookmarkSeq = RSet(r, "bookmark", "repeat", ("node_kind", "bookmark"), ("added_at", rFrom - 5), ("last_used_at", rFrom));
                    firstBookmark = $"browser/{b.StreamId}/{bookmarkSeq}";
                    // Folders carry added_at too; a later last_used_at patch omits node_kind.
                    RSet(r, "bookmark", "folder", ("node_kind", "folder"), ("added_at", rFrom - 5));
                    RSet(r, "bookmark", "chrome/p1/sparse", ("node_kind", "bookmark"), ("added_at", rFrom - 86_400_000L * 30), ("title", "Sparse"), ("url", "https://sparse"));
                    RSet(r, "bookmark", "chrome/p1/sparse", ("last_used_at", rFrom + 1));
                    Visit(r, "p1", "1", "link");
                    Visit(r, "p1", "2", "reload");
                    Visit(r, "p2", "3", "link");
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
                    TiedCopies(r);
                    RSet(r, "bookmark", "repeat", ("node_kind", "bookmark"), ("added_at", rFrom - 5), ("last_used_at", rFrom));
                    // Chrome reuses a download ID; no gone was observed between the two downloads.
                    RSet(r, "download", "reuse", ("started_at", rFrom + 2), ("url", "first"));
                    RSet(r, "download", "reuse", ("started_at", rFrom + 3), ("url", "second"));
                    Visit(r, "p1", "1", "link");
                    Visit(r, "p1", "1", "typed");
                    Visit(r, "p1", "", "link");
                    RSet(r, "page", "pg", ("browser", "chrome"), ("profile_id", "p1"), ("url", "https://cross.test"), ("title", "Cross Stream Title"));
                    RSet(r, "download", downloadKey, ("started_at", rFrom), ("url", "original"));
                    RSet(r, "download", downloadKey, ("state", "complete"), ("final_url", "redirect"), ("local_path", "/complete"));
                    r.WriteState("download", downloadKey, "gone", rNow, null);
                    return RSet(r, "download", downloadKey, ("started_at", rFrom + 1), ("state", "in_progress"));
                });

            rNow = regDay.To + 1;
            using (var laterPage = RegWriter(BrowserSchema.Schema))
            {
                laterPage.Run(r => RSet(r, "page", "other", ("browser", "chrome"), ("profile_id", "p2"),
                    ("url", "https://cross.test"), ("title", "First")));
                rNow++;
                laterPage.Run(r => RSet(r, "page", "other", ("title", "Later")));
            }

            // P1-11 & P2 Agents: cross-stream Claude/Codex prompt dedup, empty custom_title fallback,
            // Antigravity deleted conversation lineage + malformed workspace_uris + next-day sparse step revision.
            rNow = rFrom;
            using (var c1 = RegWriter(ClaudeSchema.Schema))
                c1.Run(r =>
                {
                    RSet(r, "session", "cs", ("ai_title", "AI Fallback"), ("custom_title", ""));
                    return r.WriteEvent("event", rNow, Fields(("session", "cs"), ("uuid", "u1"), ("row_type", "user"),
                        ("block_type", "text"), ("prompt_source", "human"), ("created_at", rNow), ("is_sidechain", 0),
                        ("content", """{"parts":[{"type":"text","text":"hello"}]}""")));
                });
            File.Delete(regStore.SegmentPointerFile("facts", "claude"));
            using (var c2 = RegWriter(ClaudeSchema.Schema))
                c2.Run(r => r.WriteEvent("event", rNow, Fields(("session", "cs"), ("uuid", "u1"), ("row_type", "user"),
                    ("block_type", "text"), ("prompt_source", "human"), ("created_at", rNow), ("is_sidechain", 0),
                    ("content", """{"parts":[{"type":"text","text":"hello"}]}"""))));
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
                    // A prompt first seen without created_at; its next revision dates it to day 1.
                    RSet(r, "step", "root-ag/9", ("conversation", "root-ag"), ("step_index", 9), ("step_type", "USER_INPUT"));
                    RSet(r, "step", "root-ag/9", ("created_at", rFrom + 3));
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
                var desktopRows = dev.GetProperty("rows").GetProperty(platform);
                Check(desktopRows.GetProperty("audio_session").GetInt32() == 1 && desktopRows.EnumerateObject().Count() == 1, "day counts only tables the desktop reader does not read");
                var attn = Rows(dev, "attention");
                Equal("Title B", attn.Single(a => At(a, "start") <= rFrom + 35 && At(a, "end") > rFrom + 35)
                    .GetProperty("tab").GetProperty("title").GetString(), "reconciliation_changed retains unchanged browser/window after diff-only title update");
                Check(attn.Single(a => At(a, "start") <= rFrom + 50 && At(a, "end") > rFrom + 50)
                    .GetProperty("tab").ValueKind == JsonValueKind.Null, "clock rollback unfocus overrides earlier focus");
                var visits = Rows(dev, "visits");
                Equal(6, visits.Length, "backfilled visits deduplicate by profile and visit ID, preserving visits without IDs");
                Check(visits.All(v => Text(v, "transition") != "typed"), "replayed visit cannot replace the first observation");
                Equal("Old", Text(visits.Single(v => Text(v, "transition") == "reload"), "title"), "replay cannot change the original title");
                var delayed = visits.Single(v => Text(v, "profile_id") == "p2");
                Check(Text(delayed, "title") == "First" && At(delayed, "title_observed_at") == regDay.To + 1,
                    "first later title in the same profile, even outside the day");
                var downloads = Rows(dev, "downloads");
                Equal(6, downloads.Length, "backfilled downloads deduplicate by key and start");
                Check(Text(downloads.Single(x => Text(x, "url") == "second"), "ref") != Text(downloads.Single(x => Text(x, "url") == "first"), "ref"),
                    "reused download ID without gone keeps both downloads, each with its own row");
                var smaller = regStore.FactStreams("browser").Order(StringComparer.Ordinal).First();
                foreach (var copy in new[] { visits.Single(v => Text(v, "transition") == "tie"), downloads.Single(d => Text(d, "url") == "tie") })
                    Equal(smaller, FactRef.Parse(Text(copy, "ref")!)!.Stream, "equal observation times prefer the smaller stream ID");
                Equal(rFrom, At(downloads.Single(d => Text(d, "path") == "/partial"), "start"), "first download stream wins over a later replay");
                Equal(1, downloads.Count(d => At(d, "start") == rFrom + 1), "reused download key retains distinct start");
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
                Equal(1, sMap["antigravity"].GetProperty("prompts").GetInt32(), "prompt dated by a later revision counts on its own day");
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

            var overview = await Lines(regStore, "overview", "--from", "2026-06-13", "--to", "2026-06-16", "--time-zone", "UTC");
            Check(overview.Select(o => Text(o, "date")).SequenceEqual(["2026-06-14", "2026-06-15"]), "only days with data");
            Equal(1, overview[0].GetProperty("browser").GetProperty("bookmarks_added").GetInt32(), "historical bookmark dedup");
            Equal(2, overview[1].GetProperty("browser").GetProperty("bookmarks_used").GetInt32(), "last use dedup, sparse patch keeps node_kind");
            var desktopCounts = overview[1].GetProperty("desktop");
            Check(desktopCounts.GetProperty("key_presses").GetInt32() == 1 && desktopCounts.GetProperty("mouse_presses").GetInt32() == 1 &&
                desktopCounts.GetProperty("app_switches").GetInt32() == 1, "input and app switch counts");

            string[] regDates = ["--from", "2026-06-14", "--to", "2026-06-15", "--time-zone", "UTC"];
            var regEvents = await Lines(regStore, ["events", .. regDates]);
            var fallback = regEvents.Single(e => Text(e, "kind") == "visit" && Text(e.GetProperty("data"), "profile_id") == "p2");
            Check(Text(fallback, "summary") == "First" && At(fallback.GetProperty("data"), "title_observed_at") == regDay.To + 1,
                "visit title is independent of --to");
            Check(!regEvents.Any(e => Text(e, "kind") is "key_press" or "mouse_press" or "process"), "desktop input opt-in");
            var presses = await Lines(regStore, ["events", .. regDates, "--kind", "key_press", "--kind", "mouse_press"]);
            Check(presses.Length == 2 && presses.All(e => At(e, "at") == rFrom + 150) &&
                presses.Single(e => Text(e, "kind") == "key_press").GetProperty("data").GetProperty("code").GetInt32() == 1,
                "explicit input kinds use generic data and observation time");
            Check(!regEvents.Any(e => Text(e, "kind") == "audio_session"), "unread desktop tables are opt-in");
            var audio = await Lines(regStore, ["events", .. regDates, "--kind", "audio_session", "--kind", "attention"]);
            Check(audio.Count(e => Text(e, "kind") == "audio_session") == 1 && audio.Any(e => Text(e, "kind") == "attention") &&
                At(audio.Single(e => Text(e, "kind") == "audio_session"), "at") == rFrom + 150,
                "a named table the reader does not read is listed beside the reader's entries");
            var bookmarks = regEvents.Where(e => Text(e, "kind") is "bookmark_added" or "bookmark_used").ToArray();
            Check(bookmarks.Select(e => Text(e, "kind")).SequenceEqual(["bookmark_added", "bookmark_used", "bookmark_used"]) &&
                bookmarks.Take(2).All(e => Text(e, "ref") == firstBookmark) && Text(bookmarks[2], "summary") == "Sparse" &&
                Text(bookmarks[2].GetProperty("data"), "profile_id") == "p1", "bookmark first copy and sparse use");
            var inputs = presses.Concat(bookmarks).ToArray();
            var inputRows = await Lines(regStore, ["show", .. inputs.Select(e => Text(e, "ref")!)]);
            foreach (var (e, original) in inputs.Zip(inputRows))
            {
                var kind = Text(e, "kind");
                Equal(kind is "bookmark_added" or "bookmark_used" ? "bookmark" : kind, Text(original, "kind"), "input or bookmark ref");
                var time = kind switch { "bookmark_added" => "added_at", "bookmark_used" => "last_used_at", _ => "at" };
                Equal(At(e, "at"), original.GetProperty("row").GetProperty(time).GetInt64(), "ref carries the event time");
            }

            foreach (var daily in overview)
            {
                using var buffer = new StringWriter();
                Equal(0, await Commands.Create(null, buffer).Parse(["day", "--store", regStore.Root, "--date", Text(daily, "date")!, "--time-zone", "UTC"])
                    .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }), "individual day");
                using var detail = JsonDocument.Parse(buffer.ToString());
                var device = Rows(detail.RootElement, "devices").Single();
                Equal(Text(device, "device"), Text(daily, "device"), "same device");
                var summary = device.GetProperty("summary");
                foreach (var field in new[] { "active_ms", "observed_ms", "unknown_ms" })
                    Equal(summary.GetProperty(field).GetInt64(), daily.TryGetProperty("desktop", out var totals) ? totals.GetProperty(field).GetInt64() : 0, field);
                Check(Rows(summary, "apps").Take(5).Select(a => (Text(a, "app_id"), a.GetProperty("active_ms").GetInt64()))
                    .SequenceEqual(Rows(daily.GetProperty("desktop"), "apps").Select(a => (Text(a, "app_id"), a.GetProperty("active_ms").GetInt64()))),
                    "five most active applications across midnight");
                foreach (var field in new[] { "visits", "downloads" })
                    Equal(Rows(device, field).Length, daily.GetProperty("browser").GetProperty(field).GetInt32(), field);
                var bySource = Rows(device, "agent_sessions").GroupBy(x => Text(x, "source")!).ToArray();
                Equal(bySource.Length, daily.TryGetProperty("agents", out var agents) ? agents.EnumerateObject().Count() : 0, "agent sources");
                foreach (var group in bySource)
                {
                    var counts = agents.GetProperty(group.Key);
                    Equal(group.Count(), counts.GetProperty("sessions").GetInt32(), "sessions");
                    Equal(group.Sum(s => s.GetProperty("prompts").GetInt64()), counts.GetProperty("prompts").GetInt64(), "prompts");
                }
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
                gw.Run(r => r.WriteChannel(gNow, "afk", 0, reason: "unavailable"));
                gNow += 50;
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
                var missing = Rows(dev, "streams").Single().GetProperty("missing").EnumerateArray().Select(e => e.GetString()).ToArray();
                Check(missing.SequenceEqual(["segment 000002"]), "missing segment reported");
                Check(Rows(dev, "attention").All(a => Text(a, "app") == "AppB"), "post-gap carry restores AppB instead of bleeding seg 1 AppA");
            }

            var unavailable = (await Lines(gapStore, "events", "--kind", "presence", "--time-zone", "UTC",
                "--from", "2026-03-15", "--to", "2026-03-15")).Single(e => Text(e, "summary") == "unknown");
            Check(unavailable.TryGetProperty("ref", out var outage) &&
                Text((await Lines(gapStore, "show", outage.GetString()!)).Single(), "kind") == "channel",
                "unknown presence points to the channel outage");
            var undecided = (await Lines(gapStore, "overview", "--time-zone", "UTC", "--from", "2026-03-15", "--to", "2026-03-15")).Single().GetProperty("desktop");
            Equal(At(unavailable, "end") - At(unavailable, "at"), undecided.GetProperty("unknown_ms").GetInt64(), "time that is neither active nor idle");

            var pageStore = new Store(Path.Combine(temp.FullName, "page-gap"));
            var pageTime = DateTimeOffset.Parse("2026-01-15T00:00:00Z").ToUnixTimeMilliseconds();
            string pageStream;
            using (var writer = new SegmentStreamWriter(pageStore.Root, BrowserSchema.Schema, "fixture", clockUtcMs: () => pageTime))
            {
                pageStream = writer.StreamId;
                void Page(string title) => writer.Run(r => r.WriteState("page", "chrome/a/url", "set", pageTime, null,
                    Fields(("browser", "chrome"), ("profile_id", "a"), ("url", "url"), ("title", title))));
                Page("Old");
                writer.Run(r => r.WriteState("bookmark", "b", "set", pageTime, null, Fields(("node_kind", "bookmark"), ("title", "deleted"))));
                pageTime += 31 * 86_400_000L;
                Page("Missing");
                writer.Run(r => r.WriteState("bookmark", "b", "gone", pageTime, null));
                pageTime += 28 * 86_400_000L;
                writer.Run(r => r.WriteEvent("visit", pageTime, Fields(("browser", "chrome"), ("profile_id", "a"),
                    ("visit_id", "v"), ("url", "url"), ("visited_at", pageTime), ("is_local", 1))));
                writer.Run(r => r.WriteState("bookmark", "b", "set", pageTime, null,
                    Fields(("node_kind", "bookmark"), ("added_at", pageTime), ("url", "new"))));
                pageTime++;
                writer.Run(r => r.WriteState("page", "chrome/a/url", "set", pageTime, null, Fields(("title", "New"))));
            }
            var pageSegs = pageStore.LatestSegments("facts", "browser", pageStream);
            Equal(3, pageSegs.Count, "three browser segments");
            Store.SetReadOnly(pageSegs[1].Path, false);
            File.Delete(pageSegs[1].Path);
            var addedAfterGap = (await Lines(pageStore, "events", "--kind", "bookmark_added", "--time-zone", "UTC",
                "--from", "2026-03-15", "--to", "2026-03-15")).Single();
            Check(Text(addedAfterGap.GetProperty("data"), "title") == null, "BookmarkTitleAfterGap");
            var afterGap = (await Lines(pageStore, "events", "--kind", "visit", "--time-zone", "UTC",
                "--from", "2026-03-15", "--to", "2026-03-15")).Single().GetProperty("data");
            using var pageOut = new StringWriter();
            Equal(0, await Commands.Create(null, pageOut).Parse(["day", "--store", pageStore.Root, "--date", "2026-03-15", "--time-zone", "UTC"])
                .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }), "post-gap visits");
            using (var pageDoc = JsonDocument.Parse(pageOut.ToString()))
            {
                var visitAfterGap = Rows(Rows(pageDoc.RootElement, "devices").Single(), "visits").Single();
                foreach (var row in new[] { afterGap, visitAfterGap })
                    Check(Text(row, "title") == "New" && At(row, "title_observed_at") == pageTime, "PageTitleAfterGap");
            }

            // An afk outage that recovered in an earlier segment must not own the unknown span of a later missing segment.
            var recoverStore = new Store(Path.Combine(temp.FullName, "recover-store"));
            var rClock = DateTimeOffset.Parse("2026-01-15T00:00:00Z").ToUnixTimeMilliseconds();
            string recoverStream;
            using (var rw = new SegmentStreamWriter(recoverStore.Root, DesktopSchema.For(platform), "fixture", clockUtcMs: () => rClock))
            {
                recoverStream = rw.StreamId;
                rw.Run(r => r.WriteState("system", "", "set", rClock, null, Fields(("afk_state", "active"))));
                rClock += 10;
                rw.Run(r => r.WriteChannel(rClock, "afk", 0, reason: "unavailable"));
                rClock += 10;
                rw.Run(r => r.WriteChannel(rClock, "afk", 1));
                rClock += 10;
                rw.Run(r => r.WriteState("system", "", "set", rClock, null, Fields(("afk_state", "active"))));
                rClock = DateTimeOffset.Parse("2026-02-15T00:00:00Z").ToUnixTimeMilliseconds();
                rw.Run(r => r.WriteState("system", "", "set", rClock, null, Fields(("afk_state", "idle"))));
                rClock = DateTimeOffset.Parse("2026-03-15T00:00:00Z").ToUnixTimeMilliseconds();
                rw.Run(r => r.WriteCoverage("foreground", "run", rClock, rClock, "tick"));
                rw.Stop();
            }
            var recoverSegs = recoverStore.LatestSegments("facts", platform, recoverStream);
            Equal(3, recoverSegs.Count, "recover fixture spans 3 monthly segments");
            Store.SetReadOnly(recoverSegs[1].Path, false);
            File.Delete(recoverSegs[1].Path);
            var gapUnknown = (await Lines(recoverStore, "events", "--kind", "presence", "--time-zone", "UTC",
                "--from", "2026-02-15", "--to", "2026-02-15")).Where(e => Text(e, "summary") == "unknown").ToArray();
            Check(gapUnknown.Length > 0 && gapUnknown.All(e => !e.TryGetProperty("ref", out _)),
                "unknown in a missing segment does not point at an outage that already recovered");

            var parked = Path.Combine(temp.FullName, "gap-first.sqlite");
            File.Move(gapSegs[0].Path, parked);
            var prefix = (await Lines(gapStore, "overview", "--time-zone", "UTC", "--from", "2026-03-15", "--to", "2026-03-15")).Single();
            Check(prefix.GetProperty("missing").EnumerateArray().Select(e => e.GetString()).SequenceEqual([
                $"{platform}/{gapStreamId}/segment 000001", $"{platform}/{gapStreamId}/segment 000002"]), "dated overview reports missing prefix");
            File.Move(parked, gapSegs[0].Path);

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

            // The excluded desktop source is unreadable. Time columns in this source are deliberately not alphabetical.
            var schema = new StreamSchema("facts", "fixture", [
                new("sample", ObservationKind.Event, IdentityScope.Device, false, "notify", "", "", "", [
                    new("started_at", "INTEGER", "", "utc_ms"), new("ended_at", "INTEGER", "", "utc_ms"),
                    new("note", "TEXT", ""), new("payload", "BLOB", "")])
            ]);
            using (var samples = new SegmentStreamWriter(gapStore.Root, schema, "fixture", clockUtcMs: () => from))
                samples.Run(r =>
                {
                    r.WriteEvent("sample", from, Fields(("started_at", from + 2), ("ended_at", from + 3), ("note", "one"), ("payload", new byte[] { 1 })));
                    r.WriteEvent("sample", from, Fields(("started_at", from - 1), ("ended_at", from + 4), ("note", "two")));
                    return r.WriteEvent("sample", from, Fields(("note", "no business time")));
                });
            var samplesInRange = await Lines(gapStore, ["events", .. dates, "--source", "fixture"]);
            Check(samplesInRange.Select(e => At(e, "at")).SequenceEqual([from, from, from]) &&
                samplesInRange.All(e => !e.GetProperty("data").TryGetProperty("payload", out _)),
                "unregistered tables use observation time, no blobs, excluded source stays closed");

            await CheckCollectorVisits();
            await CheckPresence();
            await CheckWindows();
            await CheckPresenceBoundaries();
            Console.WriteLine("PASS: daily activity, idle facts, remote activity, events, fact references, source inventory and multi-day overview");

            async Task CheckCollectorVisits()
            {
                var target = new Store(Path.Combine(temp.FullName, "x-sync"));
                var profile = Guid.NewGuid().ToString();
                var session = Guid.NewGuid().ToString();
                var other = Guid.NewGuid().ToString();
                const string bookmarks = "https://x.com/i/bookmarks", likes = "https://x.com/me/likes", home = "https://x.com/home";
                var start = from + 1_000;
                var end = start + 20_000;
                var config = $$"""{"browser":"edge","profileId":"{{profile}}","browserSession":"{{session}}","extensionIdentity":"fixture"}""";
                const string bilibili = "https://www.bilibili.com/history";
                var xTab = $"{profile}/{session}/t/17";
                var biliTab = $"{profile}/{session}/t/18";
                var confirmed = end + 5_000;
                var observed = end + 60_000;
                var legacy = BrowserSchema.Schema with { Kinds = BrowserSchema.Schema.Kinds.Where(k => k.Name != "collector_tab").ToArray() };
                // Leave the first run open, with no stop time or gone row for the Bilibili tab.
                using (var browser = new SegmentStreamWriter(target.Root, legacy, "fixture", profile, config, clockUtcMs: () => start, resumable: true))
                    browser.Run(r =>
                    {
                        void Navigate(long at, string url) => r.WriteState("tab", xTab, "set", at, null, Fields(("url", url)));
                        Navigate(start, bookmarks);
                        r.WriteState("tab", biliTab, "set", start + 3, null, Fields(("url", bilibili)));
                        r.WriteState("tab", xTab, "set", start + 3_000, null, Fields(("title", "Bookmarks")));
                        Navigate(start + 4_000, bookmarks);
                        Navigate(start + 8_000, likes);
                        Navigate(start + 12_000, "");
                        Navigate(start + 15_000, bookmarks);
                        r.WriteState("tab", xTab, "set", start + 16_000, null, unknownFields: ["url"]);
                        Navigate(start + 18_000, likes);
                        r.WriteState("tab", xTab, "gone", end, null);

                        long Visit(string id, string owner, string url, long at, string product = "edge") => r.WriteEvent("visit", confirmed,
                            Fields(("browser", product), ("profile_id", owner), ("visit_id", id), ("url", url),
                                ("visited_at", at), ("is_local", 1), ("transition", "link")));
                        Visit("1", profile, bookmarks, start);
                        Visit("1", profile, bookmarks, start, "chrome");
                        Visit("2", profile, likes, end + 1_000);
                        Visit("3", other, bookmarks, start + 1);
                        Visit("4", profile, home, start + 2);
                        Visit("6", profile, bilibili, start + 3);
                        Visit("7", profile, likes, start + 6_999);
                        Visit("8", profile, likes, start + 7_000);
                        Visit("9", profile, bookmarks, start + 9_000);
                        Visit("10", profile, bookmarks, start + 9_001);
                        Visit("11", profile, likes, start + 13_500);
                        Visit("12", profile, bookmarks, start + 17_500);
                        // Only the last mark, seen after reinstalling the Edge extension, duplicates the first.
                        void Mark(string owner, int age, string product = "edge") => Set(r, "bookmark", $"{product}/{owner}/42", ("node_kind", "bookmark"),
                            ("title", "Mark"), ("url", "https://mark.test"), ("added_at", start + age), ("last_used_at", start + age + 10));
                        Mark(profile, 0);
                        Mark(profile, 0, "chrome");
                        Mark(other, 1);
                        Mark(Guid.NewGuid().ToString(), 0);
                        // The same browser record, read again after the extension was reinstalled.
                        Visit("1", other, bookmarks, start);
                        Visit("4", other, home, start + 2);
                        return Visit("5", profile, likes, end + 1_001);
                    }, observedThrough: confirmed);
                Equal(13, BrowserQuery.Visits(target, day).Count(), "history without collector_tab remains readable");

                using (var browser = new SegmentStreamWriter(target.Root, BrowserSchema.Schema, "fixture", profile, config, clockUtcMs: () => observed))
                {
                    void MarkTab(string key) => browser.Run(r => r.WriteEvent("collector_tab", observed, Fields(("tab", key))));
                    MarkTab(xTab);
                    var afterX = BrowserQuery.Visits(target, day).ToArray();
                    Check(afterX.Length == 9 && afterX.Any(v => v.Value.Url == bilibili) && afterX.All(v => v.At != end + 1_000),
                        "a later marker filters visits to the closed tab in the previous segment");
                    browser.Run(r =>
                    {
                        long Visit(string id, long at) => r.WriteEvent("visit", observed, Fields(("browser", "edge"),
                            ("profile_id", profile), ("visit_id", id), ("url", bilibili), ("visited_at", at), ("is_local", 1)));
                        Visit("13", confirmed + 1_000);
                        return Visit("14", confirmed + 1_001);
                    });
                    MarkTab(biliTab);
                    MarkTab(biliTab);
                    Equal(confirmed + 1_001, BrowserQuery.Visits(target, day).Single(v => v.Value.Url == bilibili).At,
                        "replayed markers filter an unclosed tab only through its run confirmation plus one second");
                }
                var counted = DayQuery.Read(target, day).Devices.Single();
                Check(counted.BookmarksAdded == 3 && counted.BookmarksUsed == 3, "bookmark deduplication preserves browser identity");
                Check(counted.Visits.Select(v => (v.Value.Browser, v.Value.Profile, v.Value.Url)).ToHashSet().SetEquals([
                    ("chrome", profile, bookmarks), ("edge", other, bookmarks), ("edge", profile, home), ("edge", profile, likes),
                    ("edge", profile, bookmarks), ("edge", profile, bilibili)]) && counted.Visits.Count == 9,
                    "exclude only visits to the same browser, profile and URL");
                var filtered = await Lines(target, ["events", .. dates, "--source", "browser", "--kind", "visit"]);
                Check(filtered.All(e => Text(e, "kind") == "visit") &&
                    filtered.Select(e => At(e, "at")).SequenceEqual([start, start + 1, start + 2, start + 6_999, start + 9_001,
                        start + 13_500, start + 17_500, end + 1_001, confirmed + 1_001]),
                    "retain manual visits before and after navigation and while the URL is empty or unknown");
                var clippedVisits = await Lines(target, "events", "--source", "browser", "--kind", "visit",
                    "--from", day.Format(end + 1_000), "--to", day.Format(end + 1_002));
                Equal(end + 1_001, At(clippedVisits.Single(), "at"), "padded stay ends exactly at the lower query bound");

                using (var x = new SegmentStreamWriter(target.Root, XSchema.Schema, "fixture", profile, config, clockUtcMs: () => end))
                    x.Run(r => r.WriteEvent("sync", end, Fields(("sync_id", Guid.NewGuid().ToString()), ("trigger", "alarm"),
                        ("started_at", start), ("ended_at", end), ("result", "anchor_reached"))));
                Check(BrowserQuery.Visits(target, day).Any(v => v.Value.Url == home) &&
                    DayQuery.Read(target, day).Devices.Single().Visits.Any(v => v.Value.Url == home),
                    "browser and day queries ignore site-stream syncs");

                // A later run's gone row cannot stretch an earlier run's stay across a disconnect gap.
                var disconnect = new Store(Path.Combine(temp.FullName, "collector-disconnect"));
                var dTab = $"{profile}/{session}/t/29";
                var t0 = from + 10_000;
                using (var w = new SegmentStreamWriter(disconnect.Root, BrowserSchema.Schema, "fixture", profile, config, clockUtcMs: () => t0))
                {
                    w.Run(r =>
                    {
                        r.WriteEvent("collector_tab", t0, Fields(("tab", dTab)));
                        r.WriteState("tab", dTab, "set", t0, null, Fields(("url", bookmarks)));
                        return 0;
                    }, observedThrough: t0 + 1_000);
                }
                using (var w = new SegmentStreamWriter(disconnect.Root, BrowserSchema.Schema, "fixture", profile, config, clockUtcMs: () => t0 + 3_600_000))
                {
                    w.Run(r =>
                    {
                        r.WriteState("tab", dTab, "gone", t0 + 3_600_000, null);
                        r.WriteEvent("visit", t0 + 3_600_000, Fields(("browser", "edge"), ("profile_id", profile),
                            ("visit_id", "d1"), ("url", bookmarks), ("visited_at", t0 + 500), ("is_local", 1)));
                        return r.WriteEvent("visit", t0 + 3_600_000, Fields(("browser", "edge"), ("profile_id", profile),
                            ("visit_id", "d2"), ("url", bookmarks), ("visited_at", t0 + 1_800_000), ("is_local", 1)));
                    }, observedThrough: t0 + 3_600_000);
                }
                Equal(t0 + 1_800_000, BrowserQuery.Visits(disconnect, day).Single().At,
                    "a manual visit during a disconnect gap is not filtered by a later run's gone row");

                // A carry after a missing segment starts no earlier than the post-gap segment's creation time.
                var gapped = new Store(Path.Combine(temp.FullName, "collector-gap"));
                var gTab = $"{profile}/{session}/t/31";
                var gNow = DateTimeOffset.Parse("2026-01-15T00:00:00Z").ToUnixTimeMilliseconds();
                var g3 = gNow + 59 * 86_400_000L;
                using (var w = new SegmentStreamWriter(gapped.Root, BrowserSchema.Schema, "fixture", profile, config, clockUtcMs: () => gNow))
                {
                    w.Run(r =>
                    {
                        r.WriteEvent("collector_tab", gNow, Fields(("tab", gTab)));
                        return r.WriteState("tab", gTab, "set", gNow, null, Fields(("url", bookmarks)));
                    }, observedThrough: gNow + 5_000);
                    gNow += 31 * 86_400_000L;
                    w.Run(r => r.WriteState("tab", gTab, "set", gNow, null, Fields(("title", "Mid"))), observedThrough: gNow + 5_000);
                    gNow = g3;
                    w.Run(r =>
                    {
                        r.WriteEvent("visit", g3 + 10_000, Fields(("browser", "edge"), ("profile_id", profile),
                            ("visit_id", "g1"), ("url", bookmarks), ("visited_at", g3 - 10_000), ("is_local", 1)));
                        return r.WriteEvent("visit", g3 + 10_000, Fields(("browser", "edge"), ("profile_id", profile),
                            ("visit_id", "g2"), ("url", bookmarks), ("visited_at", g3 + 5_000), ("is_local", 1)));
                    }, observedThrough: g3 + 30_000);
                }
                var gStream = gapped.FactStreams("browser").Single();
                var gSegs = gapped.LatestSegments("facts", "browser", gStream);
                Equal(3, gSegs.Count, "3 collector gap segments created");
                Store.SetReadOnly(gSegs[1].Path, false);
                File.Delete(gSegs[1].Path);
                Equal(g3 - 10_000, BrowserQuery.Visits(gapped, new(TimeZoneInfo.Utc, g3 - 60_000, g3 + 60_000)).Single().At,
                    "a post-gap carry does not filter visits before the post-gap segment existed");
            }

            async Task CheckPresenceBoundaries()
            {
                // Only the middle 40 ms are reciprocal. The last 30 ms are a one-way connection from B.
                DaySummary Desktop(string key, params (int Start, int End, string Id)[] apps) =>
                    new(new FactDevice(key, null, new("fixture", [], new(platform, key), [])),
                        [new(0, 100, new("active", key == "A"))], apps.Select(a => new AttentionSpan(a.Start, a.End,
                            new(new(null, a.Id), null, null), a.End - a.Start)).ToList(), []);
                var a = Desktop("A", (0, 70, "com.apple.ScreenSharing"));
                Check(RemoteDesktop.IsClient("com.apple.screensharing"), "bundle IDs ignore case");
                var b = Desktop("B", (30, 100, "rfbdesk.exe"));
                RemoteDesktop.Resolve([b, a]);
                Check(a.Remote == 70 && b.Remote == 30 && a.Active + b.Active == 100, "MutualRemoteCountsOnce");
                Check(b.Attention.Single() is { Active: 40, Deducted: 30 } && b.DeductedSpans is [{ Start: 70, End: 100 }], "keep reciprocal time already deducted on the other device");
                Check(a.Estimated == a.Active && b.Estimated == 0, "estimated activity leaves out the remote part too");
                var wsl = Desktop("W", (0, 50, "msrdc.exe"), (50, 100, "mstsc.exe"));
                RemoteDesktop.Resolve([wsl, Desktop("M")]);
                Check(wsl.Remote == 50 && wsl.Attention[0].Remote == null && wsl.Attention[1].Remote != null, "WslIsLocal");

                var target = new Store(Path.Combine(temp.FullName, "presence-boundaries"));
                var t = DayRange.Create("2026-07-01", "UTC").From;
                now = t;
                SegmentStreamWriter Write(StreamSchema schema) => new(target.Root, schema, "fixture", clockUtcMs: () => now);
                using (var system = Write(DesktopSchema.For(platform)))
                {
                    system.Run(r =>
                    {
                        Set(r, "system", "", ("afk_state", "idle"));
                        Set(r, "audio_session", "remote", ("app_id", "com.apple.ScreenSharing"));
                        return Set(r, "audio_session", "remote", ("output_active", 1));
                    });
                    now = t + 5;
                    system.Run(r => Set(r, "audio_session", "remote", ("output_active", 0)));
                    now = t + 300;
                }
                string notification = "", wake = "";
                using (var claude = Write(ClaudeSchema.Schema))
                    claude.Run(r =>
                    {
                        long Block(int offset, string role, string type, string? via = null) => r.WriteEvent("event", now,
                            Fields(("session", "s"), ("uuid", offset.ToString()), ("created_at", t + offset), ("row_type", role),
                                ("block_type", type), ("is_sidechain", 0), ("prompt_source", via),
                                // A user text without a prompt source is a hidden notification.
                                ("content", type == "text" && (role == "assistant" || via != null) ? """{"parts":[{"type":"text","text":"hello"}]}""" : null)));
                        Block(10, "user", "text", "typed");
                        Block(20, "assistant", "text");
                        Block(25, "system", "turn_duration");
                        Block(35, "assistant", "text");
                        Block(40, "user", "text", "typed");
                        r.WriteEvent("event", now, Fields(("session", "s"), ("uuid", "mixed"), ("created_at", t + 43),
                            ("row_type", "user"), ("block_type", "text"), ("is_sidechain", 0),
                            ("content", """{"parts":[{"type":"text","text":"note"}],"tools":[{"type":"tool_result","index":1,"id":"t"}]}""")));
                        Block(45, "assistant", "text");
                        var seq = Block(60, "user", "text");
                        notification = $"claude/{claude.StreamId}/{seq}";
                        return Block(70, "assistant", "text");
                    });
                using (var ag = Write(AntigravitySchema.Schema))
                    ag.Run(r =>
                    {
                        long Step(int index, string type, int? at, int observed) => r.WriteState("step", $"ag/{index}", "set",
                            t + observed, null, Fields(("step_type", type), ("created_at", t + at)));
                        Step(1, "USER_INPUT", 80, 80);
                        Step(2, "PLANNER_RESPONSE", 90, 90);
                        var seq = Step(3, "SYSTEM_MESSAGE", 110, 110);
                        wake = $"antigravity/{ag.StreamId}/{seq}";
                        Step(4, "GENERIC", 120, 120);
                        Step(5, "USER_INPUT", 130, 130);
                        Step(6, "GENERIC", null, 155);
                        Step(7, "PLANNER_RESPONSE", 140, 155);
                        Step(8, "USER_INPUT", 160, 160);
                        Step(9, "GENERIC", 170, 180);
                        r.WriteState("step", "ag/9", "set", t + 185, null, unknownFields: ["created_at"]);
                        Step(10, "USER_INPUT", 190, 190);
                        Step(11, "GENERIC", 200, 200);
                        Step(12, "PLANNER_RESPONSE", 210, 210);
                        r.WriteState("step", "ag/12", "set", t + 215, null, unknownFields: ["step_type"]);
                        Step(13, "USER_INPUT", 220, 220);
                        return r.WriteState("step", "ag/13", "set", t + 225, null, unknownFields: ["step_type"]);
                    });
                var presence = await Lines(target, "events", "--kind", "presence", "--source", platform,
                    "--from", day.Format(t), "--to", day.Format(t + 300));
                bool Turn(int start, int end, string? reference = null) => presence.Any(p =>
                    At(p, "at") == t + start && At(p, "end") == t + end && p.GetProperty("data").TryGetProperty("while_refs", out var refs) &&
                    (reference == null || refs[0].GetString() == reference));
                Check(!presence[0].GetProperty("data").TryGetProperty("while", out _), "RemoteAudioSessionId");
                Check(Turn(10, 25), "ClaudeTurnDuration");
                Check(Turn(40, 45) && Turn(60, 70, notification), "ClaudeNotificationStartsTurn");
                Check(Turn(80, 90) && Turn(110, 120, wake), "AntigravitySystemStartsTurn");
                Check(Turn(130, 140), "AntigravityLastOutputByIndex");
                Check(Turn(160, 180), "AntigravityUnknownCreatedAt");
                Check(Turn(190, 200), "AntigravityUnknownStepType");
                var session = (await Lines(target, "events", "--source", "antigravity", "--kind", "session",
                    "--from", day.Format(t), "--to", day.Format(t + 300))).Single();
                Equal(4, session.GetProperty("data").GetProperty("prompts").GetInt32(), "AntigravityUnknownPromptType");
            }

            // Edge tabs, estimated activity and the sessions named by terminal and assistant windows.
            async Task CheckWindows()
            {
                var target = new Store(Path.Combine(temp.FullName, "windows"));
                var t = DayRange.Create("2026-07-01", "UTC").From;
                now = t;
                SegmentStreamWriter Write(StreamSchema schema) => new(target.Root, schema, "fixture", clockUtcMs: () => now);
                var edge = platform == "windows" ? "msedge.exe" : "com.microsoft.edgemac";
                Check(ActivityQuery.IsBrowser("windows", new("Edge", "msedge.exe")) &&
                    ActivityQuery.IsBrowser("macos", new("Edge", "com.microsoft.edgemac")), "Edge desktop app IDs");
                var terminal = platform == "windows" ? "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App" : "com.apple.Terminal";
                string[] titles = ["Orisumi — Fix the — reader — claude", "Older name | shenx", "Shared", "Nothing here", "Child task", "Twice — Folder — claude", "Reviewer"];
                using (var system = Write(DesktopSchema.For(platform)))
                {
                    system.Run(r =>
                    {
                        Set(r, "process", "edge", ("app_name", "Edge"), ("app_id", edge));
                        Set(r, "process", "terminal", ("app_name", "Terminal"), ("app_id", terminal));
                        Set(r, "process", "editor", ("app_name", "Editor"), ("app_id", "editor"));
                        Set(r, "process", "agy", ("app_name", "Antigravity"), ("app_id", "com.google.antigravity"));
                        Set(r, "window", "edge", ("process", "edge"), ("title", "Page"));
                        Set(r, "window", "terminal", ("process", "terminal"));
                        Set(r, "window", "editor", ("process", "editor"), ("title", "Shared — Fix the — reader"));
                        Set(r, "window", "agy", ("process", "agy"), ("title", "A plan that is lo..."));
                        Set(r, "focus", "", ("process", "edge"), ("window", "edge"));
                        return r.WriteState("system", "", "set", now, "import", Fields(("afk_state", "active"), ("afk_estimated", 1)));
                    });
                    now = t + 10;
                    system.Run(r => Set(r, "system", "", ("afk_state", "active")));
                    foreach (var title in titles)
                    {
                        now += 10;
                        system.Run(r =>
                        {
                            Set(r, "window", "terminal", ("title", title));
                            return Set(r, "focus", "", ("process", "terminal"), ("window", "terminal"));
                        });
                    }
                    foreach (var process in new[] { "editor", "agy" })
                    {
                        now += 10;
                        system.Run(r => Set(r, "focus", "", ("process", process), ("window", process)));
                    }
                    now += 10;
                }
                now = t;
                using (var browser = Write(BrowserSchema.Schema))
                {
                    browser.Run(r =>
                    {
                        Set(r, "browser", "b", ("browser", "edge"), ("focused_window", "w"));
                        Set(r, "window", "w", ("active_tab", "t"));
                        return Set(r, "tab", "t", ("url", "https://edge.test"), ("title", "Page"));
                    });
                    now = t + 200;
                    browser.Stop();
                }
                // Titles can be read long after the window showed them.
                now = t + 86_400_000;
                using (var claude = Write(ClaudeSchema.Schema))
                    claude.Run(r =>
                    {
                        Set(r, "session", "reader", ("ai_title", "Fix the — reader"));
                        Set(r, "session", "twin", ("ai_title", "Shared"));
                        Set(r, "session", "renamed", ("ai_title", "Older name"));
                        Set(r, "session", "child", ("parent_session", "reader"), ("ai_title", "Child task"));
                        return Set(r, "session", "renamed", ("custom_title", "New name"));
                    });
                using (var codex = Write(CodexSchema.Schema))
                    codex.Run(r =>
                    {
                        Set(r, "thread", "twin", ("name", "Shared"));
                        Set(r, "thread", "folder", ("name", "Folder"));
                        // A guardian names no parent.
                        Set(r, "thread", "guardian", ("name", "Reviewer"), ("source", """{"subagent":{"other":"guardian"}}"""));
                        return Set(r, "thread", "twice", ("name", "Twice"));
                    });
                using (var ag = Write(AntigravitySchema.Schema))
                    ag.Run(r => Set(r, "conversation", "plan", ("title", "A plan that is longer than its window title")));

                string[] range = ["--from", "2026-07-01", "--to", "2026-07-01", "--time-zone", "UTC"];
                using var buffer = new StringWriter();
                Equal(0, await Commands.Create(null, buffer).Parse(["day", "--store", target.Root, "--date", "2026-07-01", "--time-zone", "UTC"])
                    .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }), "day with windows");
                using var detail = JsonDocument.Parse(buffer.ToString());
                var local = Rows(detail.RootElement, "devices").Single();
                var events = await Lines(target, ["events", .. range, "--source", platform]);
                foreach (var rows in new[] { Rows(local, "attention"),
                             events.Where(e => Text(e, "kind") == "attention").Select(e => e.GetProperty("data")).ToArray() })
                {
                    Check(Text(rows.Single(a => Text(a, "app") == "Edge").GetProperty("tab"), "url") == "https://edge.test", "Edge tab");
                    string? Session(string? title) => rows.Single(a => Text(a, "title") == title).TryGetProperty("agent", out var agent)
                        ? $"{Text(agent, "source")}/{Text(agent, "id")}" : null;
                    Check(titles.Select(Session).SequenceEqual(["claude/reader", "claude/renamed", null, null, null, null, null]),
                        "session by its title at the time, not for shared titles, a title beside another, or children");
                    Check(Session("Shared — Fix the — reader") == null && Session("A plan that is lo...") == "antigravity/plan",
                        "only terminals and assistants name sessions, cut titles match by their start");
                }
                foreach (var rows in new[] { Rows(local, "presence"),
                             events.Where(e => Text(e, "kind") == "presence").Select(e => e.GetProperty("data")).ToArray() })
                    Check(rows.Where(p => Text(p, "state") == "active").Select(p => p.TryGetProperty("estimated", out var e) && e.GetBoolean())
                        .SequenceEqual([true, false]), "an estimate does not merge with observed activity");
                var overview = (await Lines(target, ["overview", .. range])).Single().GetProperty("desktop");
                foreach (var totals in new[] { overview, local.GetProperty("summary") })
                    Check(totals.GetProperty("active_ms").GetInt64() == 110 && totals.GetProperty("active_estimated_ms").GetInt64() == 10, "estimated part of the active time");
            }

            async Task CheckPresence()
            {
                var target = new Store(Path.Combine(temp.FullName, "presence"));
                var t = DayRange.Create("2026-07-01", "UTC").From;
                now = t - 100;
                SegmentStreamWriter Write(StreamSchema schema) => new(target.Root, schema, "fixture", clockUtcMs: () => now);
                string audioRef;
                using (var system = Write(DesktopSchema.For(platform)))
                {
                    system.Run(r =>
                    {
                        Set(r, "system", "", ("afk_state", "idle"));
                        Set(r, "process", "chrome", ("app_name", "Chrome"));
                        Set(r, "process", "client", ("app_id", "orchardscreen.exe"));
                        Set(r, "process", "second", ("app_id", "rfbdesk.exe"));
                        return Set(r, "audio_session", "a", ("process", "chrome"));
                    });
                    var seq = system.Run(r => Set(r, "audio_session", "a", ("output_active", 1)));
                    audioRef = $"{platform}/{system.StreamId}/{seq}";
                    now = t + 10;
                    system.Run(r =>
                    {
                        Set(r, "audio_session", "b", ("app_name", "Music"), ("output_active", 1));
                        return Set(r, "audio_session", "c", ("app_name", "Music"), ("output_active", 1));
                    });
                    now = t + 20;
                    system.Run(r => r.WriteState("audio_session", "a", "gone", now, null));
                    now = t + 30;
                    system.Run(r => r.WriteChannel(now, "audio_output", 0, reason: "unavailable"));
                    now = t + 40;
                    system.Run(r => r.WriteChannel(now, "audio_output", 1));
                    now = t + 50;
                    system.Run(r =>
                    {
                        // A remote desktop client plays the other device's sound: no fact, no split.
                        Set(r, "audio_session", "d", ("process", "client"), ("app_name", "Remote"), ("output_active", 1));
                        return Set(r, "audio_session", "b", ("output_active", 1));
                    });
                    now = t + 60;
                    system.Run(r => Set(r, "audio_session", "b", ("output_active", 0)));
                    now = t + 90;
                    system.Run(r => Set(r, "focus", "", ("process", "client")));
                    now = t + 100;
                    system.Run(r => Set(r, "system", "", ("afk_state", "active")));
                    now = t + 60_200;
                    system.Run(r => Set(r, "focus", "", ("process", "second")));
                    now = t + 60_240;
                }
                using (var codex = Write(CodexSchema.Schema))
                    codex.Run(r =>
                    {
                        Set(r, "turn", "thread/1", ("started_at", t - 10));
                        return Set(r, "turn", "thread/1", ("ended_at", t + 25));
                    });
                using (var vr = Write(VRChatSchema.Schema))
                    vr.Run(r =>
                    {
                        Set(r, "launch", "desktop", ("started_at", t), ("mode", "desktop"), ("quit_at", t + 5));
                        Set(r, "launch", "game", ("started_at", t + 5));
                        Set(r, "launch", "game", ("mode", "vr"));
                        return r.WriteEvent("event", now, Fields(("launch", "game"), ("line", 1), ("kind", "video"), ("logged_at", t + 15)));
                    });
                using (var claude = Write(ClaudeSchema.Schema))
                    claude.Run(r =>
                    {
                        long Block(int offset, string role, string type, string? via = null) => r.WriteEvent("event", now,
                            Fields(("session", "s"), ("uuid", offset.ToString()), ("created_at", t + offset), ("row_type", role),
                                ("block_type", type), ("is_sidechain", 0), ("prompt_source", via),
                                // A user text without a prompt source is a hidden notification.
                                ("content", type == "text" && (role == "assistant" || via != null) ? """{"parts":[{"type":"text","text":"hello"}]}""" : null)));
                        Block(30, "user", "text", "typed");
                        Block(35, "assistant", "tool_use");
                        Block(45, "user", "tool_result");
                        Block(47, "attachment", "date");
                        return Block(48, "user", "text", "typed");
                    });
                using (var ag = Write(AntigravitySchema.Schema))
                    ag.Run(r =>
                    {
                        Set(r, "step", "ag/1", ("step_type", "USER_INPUT"), ("created_at", t + 60));
                        Set(r, "step", "ag/2", ("step_type", "PLANNER_RESPONSE"), ("created_at", t + 70));
                        Set(r, "step", "ag/3", ("step_type", "GENERIC"), ("created_at", t + 80));
                        return Set(r, "step", "ag/4", ("step_type", "SYSTEM_MESSAGE"), ("created_at", t + 85));
                    });

                var peer = platform == "windows" ? "macos" : "windows";
                void Peer(string name, int start, int end)
                {
                    File.Delete(target.SegmentPointerFile("facts", peer));
                    now = t + start;
                    string path;
                    using (var writer = Write(DesktopSchema.For(peer)))
                    {
                        writer.Run(r => Set(r, "system", "", ("afk_state", "active")));
                        path = writer.CurrentPath;
                        now = t + end;
                    }
                    using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                    db.Open();
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = """
                        UPDATE _segment SET platform=$platform,hardware_uuid=$name,machine_guid=$name;
                        UPDATE _runs SET host_json=json_object('hostName',$name)
                        """;
                    cmd.Parameters.AddWithValue("$platform", peer);
                    cmd.Parameters.AddWithValue("$name", name);
                    cmd.ExecuteNonQuery();
                }
                Peer("short", 90, 130);
                Peer("long", 120, 175);
                const string date = "2026-07-01";
                string[] bounds = ["--from", date, "--to", date, "--time-zone", "UTC"];
                using var buffer = new StringWriter();
                Equal(0, await Commands.Create(null, buffer).Parse(["day", "--store", target.Root, "--date", date, "--time-zone", "UTC"])
                    .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }), "day with idle facts");
                using var detail = JsonDocument.Parse(buffer.ToString());
                var local = Rows(detail.RootElement, "devices").Single(d => d.GetProperty("this_host").GetBoolean());
                var idle = Rows(local, "presence").Where(p => Text(p, "state") == "idle").ToDictionary(p => At(p, "start") - t);
                string[] Strings(JsonElement row, string key) => Rows(row, key).Select(v => v.GetString()!).ToArray();
                Check(idle.Keys.SequenceEqual([0L, 5, 10, 15, 20, 25, 30, 45, 50, 60, 80]), "split idle at fact and app changes");
                Check(Strings(idle[10], "while").SequenceEqual(["audio_playing", "agent_running", "in_vr"]) &&
                    Strings(idle[10], "while_apps").SequenceEqual(["Chrome", "Music"]) &&
                    Strings(idle[20], "while_apps").SequenceEqual(["Music"]), "ordered facts, distinct apps and gone");
                var references = Strings(idle[10], "while_refs");
                Equal(audioRef, Strings(idle[5], "while_refs")[0], "rollover keeps the original audio change");
                var evidence = await Lines(target, ["show", .. references]);
                Check(evidence.Select(e => Text(e, "kind")).SequenceEqual(["audio_session", "turn", "launch"]) &&
                    Text(evidence[2].GetProperty("row"), "mode") == "vr", "while refs resolve to the supporting rows in order");
                Check(Strings(idle[30], "while_refs").Single().StartsWith("claude/") && !idle[45].TryGetProperty("while", out _) &&
                    Strings(idle[50], "while_apps").SequenceEqual(["Music"]) &&
                    Strings(idle[60], "while_refs").Single().StartsWith("antigravity/"), "channel needs a new value after recovery, turn ends");
                var filtered = (await Lines(target, "events", "--source", platform, "--kind", "presence",
                    "--from", day.Format(t + 11), "--to", day.Format(t + 14))).Single();
                Check(Strings(filtered.GetProperty("data"), "while_refs").SequenceEqual(references), "clipped presence opens all dependencies");
                var attention = await Lines(target, ["events", .. bounds, "--source", platform, "--kind", "attention"]);
                foreach (var entries in new[] { Rows(local, "attention"), attention.Select(e => e.GetProperty("data")).ToArray() })
                {
                    var first = entries.Single(e => Text(e, "app_id") == "orchardscreen.exe");
                    Check(Text(first.GetProperty("remote"), "device_name") == "long" && first.GetProperty("active_ms").GetInt64() == 60_025 &&
                        first.GetProperty("remote_ms").GetInt64() == 75, "longest peer label, union of actual deductions");
                    Check(!entries.Single(e => Text(e, "app_id") == "rfbdesk.exe").TryGetProperty("remote", out _), "no active peer");
                }
                var daily = await Lines(target, ["overview", .. bounds]);
                var desktop = daily.Single(d => Text(d, "device") == Text(local, "device")).GetProperty("desktop");
                var summary = local.GetProperty("summary");
                foreach (var totals in new[] { desktop, summary })
                    Check(totals.GetProperty("active_ms").GetInt64() == 60_065 && totals.GetProperty("remote_ms").GetInt64() == 75,
                        "deduct only simultaneous activity, union across peers");
                foreach (var entries in new[] { Rows(summary, "apps"), Rows(summary, "titles"), Rows(desktop, "apps") })
                {
                    var client = entries.Single(e => Text(e, "app_id") == "orchardscreen.exe");
                    Check(client.GetProperty("active_ms").GetInt64() == 60_025 && client.GetProperty("remote_ms").GetInt64() == 75 &&
                        (!client.TryGetProperty("foreground_ms", out var foreground) || foreground.GetInt64() == 60_110),
                        "apps and titles deduct exactly the attention overlap and retain foreground time");
                }
                var counts = desktop.GetProperty("idle_while");
                Check(desktop.GetProperty("idle_ms").GetInt64() == 100 && counts.GetProperty("audio_playing").GetInt64() == 40 &&
                    counts.GetProperty("agent_running").GetInt64() == 60 && counts.GetProperty("in_vr").GetInt64() == 10, "overlapping idle totals");
            }


            long Set(SegmentRound r, string table, string key, params (string, object?)[] values) =>
                r.WriteState(table, key, "set", now, null, Fields(values));
        }
        finally { DeleteFixture(temp); }

        static Dictionary<string, object?> Fields(params (string Name, object? Value)[] fields) => fields.ToDictionary(p => p.Name, p => p.Value);
        static JsonElement[] Rows(JsonElement row, string field) => row.GetProperty(field).EnumerateArray().ToArray();
        static string? Text(JsonElement row, string field) => row.GetProperty(field).GetString();
        static long At(JsonElement row, string field) => DateTimeOffset.Parse(Text(row, field)!, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
        static Store PhoneChecks(string root, DayRange day)
        {
            var from = day.From;
            const long minute = 60_000;
            // Every read is a run of its own, unless it follows on the previous one. Times are minutes of the day.
            Store Phone(string name, params (long Start, long End, string? Gap, (double At, string Type, string App, string Activity)[] Events)[] reads)
            {
                var store = new Store(Path.Combine(root, name));
                foreach (var (i, (start, end, gap, events)) in reads.Index())
                {
                    var clock = from + start * minute;
                    using var phone = new SegmentStreamWriter(store.Root, AndroidSchema.Schema, "fixture", clockUtcMs: () => clock);
                    phone.Run(r =>
                    {
                        if (gap != null) r.WriteCoverage("usage", "replay", Math.Min(from + reads[i - 1].End * minute, clock), clock, gap);
                        r.WriteChannel(clock, "usage", 1, "replay");
                        if (name == "quiet") r.WriteChannel(clock, "touch", 1, "notify");
                        r.WriteState("app", "video", "set", clock, "snapshot", Fields(("name", "视频")));
                        return r.WriteState("system", "", "set", clock, "snapshot", Fields(("time_zone", "Asia/Tokyo")));
                    }, observedThrough: clock);
                    clock = from + end * minute;
                    phone.Run(r =>
                    {
                        foreach (var (at, type, app, activity) in events)
                            r.WriteEvent("usage", clock, Fields(("occurred_at", from + (long)(at * minute)), ("type", type),
                                ("package_name", app), ("activity", activity), ("occurrence", 1)), eventAtUtcMs: from + (long)(at * minute));
                        if (name == "usual") r.WriteEvent("touch_press", from + 22 * minute, Fields(("finger", 0), ("rotation", 0)));
                        return 0L;
                    }, observedThrough: clock);
                    // Access was lost a while after the last read.
                    clock += 5 * minute;
                    phone.Run(r => r.WriteChannel(clock, "usage", 0, "replay", "permission_denied"), confirm: false);
                }
                foreach (var path in store.LatestSegments("facts", "android", store.FactStreams("android").Single()).Select(s => s.Path))
                {
                    using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                    db.Open();
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = "UPDATE _segment SET platform='android',hardware_uuid='123456789abcdef0',machine_guid=NULL";
                    cmd.ExecuteNonQuery();
                }
                return store;
            }
            DayDevice Read(Store store) => DayQuery.Read(store, day).Devices.Single();
            string Minutes(long at) => ((at - from) / (double)minute).ToString("0.##", CultureInfo.InvariantCulture);
            string Presence(Store store) => string.Join(' ', Read(store).Summary.Presence.Select(p => $"{p.State}:{Minutes(p.Start)}-{Minutes(p.End)}"));
            string Attention(Store store) => string.Join(' ', Read(store).Summary.Attention
                .Select(a => $"{a.Value.App.Name ?? a.Value.App.Id ?? "?"}:{Minutes(a.Start)}-{Minutes(a.End)}/{Minutes(from + a.Active)}"));

            var usual = Phone("usual", (10, 100, null, [
                (20, "SCREEN_ON", "", ""), (21, "UNLOCKED", "", ""), (21, "RESUMED", "home", "h"),
                (25, "PAUSED", "home", "h"), (25.01, "RESUMED", "video", "a"), (25.02, "STOPPED", "home", "h"),
                (30, "PAUSED", "video", "a"), (30.01, "RESUMED", "video", "b"), (30.02, "STOPPED", "video", "a"),
                (40, "SCREEN_OFF", "", ""), (40.01, "LOCKED", "", ""), (40.02, "PAUSED", "video", "b"), (40.03, "STOPPED", "video", "b"),
                (60, "SCREEN_ON", "", ""), (61, "SCREEN_OFF", "", "")]));
            var end = Minutes(day.To);
            Equal($"unobserved:0-10 screen_off:10-20 locked:20-21 active:21-40 screen_off:40-60 locked:60-61 screen_off:61-100 unobserved:100-{end}",
                Presence(usual), "a phone that is off, locked, in use and not observed are four things");
            Equal("?:20-21/0 home:21-25.01/4.01 视频:25.01-40/14.99 视频:60-61/0", Attention(usual), "an app stays in front while its own screens change");
            var phone = Read(usual);
            Check(phone is { HasPhone: true, HasDesktop: false } && phone.TimeZones.SequenceEqual(["Asia/Tokyo"]) && phone.Rows["android"]["usage"] == 15,
                "a phone is no desktop, and its raw rows are still counted");
            var entries = EventQuery.Read(usual, day, ["android"], [], null).ToArray();
            Check(entries.All(e => e.Kind is "presence" or "attention" && e.Device == "android:123456789abcdef0") &&
                entries.First(e => e is { Kind: "attention", Data: var d } && (string?)d["app_id"] == "video") is { Ref: not null, Data: var video } &&
                (string?)video["app"] == "视频" && (long)video["active_ms"]! == (long)(14.99 * minute), "events give the same spans with a reference");
            var uses = EventQuery.Read(usual, day, ["android"], ["usage"], null).ToArray();
            Check(uses.Length == 15 && uses[0].At == from + 20 * minute &&
                (string?)uses[0].Data["occurred_at"] == day.Format(uses[0].At), "usage follows the system event time");
            Equal(1, EventQuery.Read(usual, day, ["android"], ["touch_press"], null).Count(), "one phone touch");
            using (var output = new StringWriter())
            {
                DayJson.Write(new(bytes => output.Write(System.Text.Encoding.UTF8.GetString(bytes))), day, [phone]);
                using var json = JsonDocument.Parse(output.ToString());
                Equal((long)(19 * minute), json.RootElement.GetProperty("devices")[0].GetProperty("summary").GetProperty("active_ms").GetInt64(), "day output of a phone");
            }

            Equal("unobserved,active,unobserved", string.Join(',', Read(Phone("on", (10, 100, null, [(50, "RESUMED", "video", "a")]))).Summary.Presence.Select(p => p.State)),
                "without any screen event an app can only have come up on a screen that was on all along");
            Equal($"unobserved:0-10 unknown:10-100 unobserved:100-{end}", Presence(Phone("quiet", (10, 100, null, []))), "a log without events does not tell whether the screen was on");
            Equal("?:10-20/10 视频:20-50/30 chat:50-60.02/10.02 视频:60.02-100/39.98", Attention(Phone("split", (10, 100, null, [
                (20, "RESUMED", "video", "a"), (50, "RESUMED", "chat", "c"), (60, "PAUSED", "chat", "c"), (60.02, "STOPPED", "chat", "c")]))),
                "of two on the screen the later one counts, and the other again once it is closed");
            Equal("?:10-20/10 视频:20-40/20 home:40-100/60", Attention(Phone("same", (10, 100, null, [
                (20, "RESUMED", "video", "a"), (30, "PAUSED", "video", "a"), (30.01, "RESUMED", "video", "a"), (30.02, "STOPPED", "video", "a"),
                (40, "RESUMED", "home", "h"), (41, "STOPPED", "video", "a"), (50, "PAUSED", "home", "h"), (50.01, "RESUMED", "home", "h")]))),
                "a screen that opened another of its own class, and one that was stopped without a pause");
            Equal($"unobserved:0-10 active:10-30 screen_off:30-40 locked:40-41 active:41-50 screen_off:50-100 unobserved:100-{end}", Presence(Phone("boot", (10, 100, null, [
                (20, "RESUMED", "video", "a"), (30, "SHUTDOWN", "", ""), (40, "STARTUP", "", ""), (41, "UNLOCKED", "", ""), (41.01, "RESUMED", "home", "h"), (50, "SCREEN_OFF", "", "")]))),
                "a boot starts over");
            Equal($"screen_off:0-30 locked:30-31 active:31-100 unobserved:100-{end}", Presence(Phone("night", (-60, 100, null, [
                (-50, "SCREEN_ON", "", ""), (-40, "SCREEN_OFF", "", ""), (30, "SCREEN_ON", "", ""), (31, "UNLOCKED", "", "")]))),
                "a phone that was already off when the day began was observed all the same");
            Equal("unobserved:0-1400 screen_off:1400-1450 locked:1450-1500", Presence(Phone("evening", (1400, 1600, null, [
                (1450, "SCREEN_ON", "", ""), (1510, "UNLOCKED", "", "")]))), "what the day ends with does not depend on where the question ends");
            Equal($"unobserved:0-10 screen_off:10-20 active:20-50 unknown:50-60 unobserved:60-110 screen_off:110-111 active:111-200 unobserved:200-{end}",
                Presence(Phone("back", (10, 100, null, [(20, "SCREEN_ON", "", ""), (90, "RESUMED", "video", "a")]), (50, 60, "clock_rollback", []),
                    (120, 200, "retention_uncertain", [(110, "SCREEN_OFF", "", ""), (111, "SCREEN_ON", "", "")]))),
                "after the clock was set back, what an earlier run read does not vouch for a later one");
            Equal("?:0-10/10 A:10-20/10 B:20-30.02/10.02 C:30.02-40.01/9.99 B:40.01-100/59.99", Attention(Phone("over", (0, 100, null, [
                (10, "RESUMED", "A", "a"), (20, "RESUMED", "B", "b"), (30, "PAUSED", "B", "b"), (30.01, "RESUMED", "B", "b"), (30.02, "RESUMED", "C", "c"),
                (30.03, "STOPPED", "B", "b"), (40, "PAUSED", "C", "c"), (40.01, "STOPPED", "C", "c")]))), "a window over split view gives way to the app under it");
            // Left alone on its home screen, a phone counts as put down after five minutes, as a computer does without input.
            var rested = Phone("rested", (10, 100, null, [
                (20, "SCREEN_ON", "", ""), (20.5, "UNLOCKED", "", ""), (21, "RESUMED", "com.miui.home", "h"), (24, "RESUMED", "video", "a"),
                (40, "RESUMED", "com.miui.home", "h"), (52, "RESUMED", "video", "a"), (53, "RESUMED", "com.miui.home", "h"), (70, "SCREEN_OFF", "", "")]));
            Equal($"unobserved:0-10 screen_off:10-20 locked:20-20.5 active:20.5-45 idle:45-52 active:52-58 idle:58-70 screen_off:70-100 unobserved:100-{end}",
                Presence(rested), "a phone lying on its home screen is not in use, an app without events is");
            Equal("?:20-21/0.5 com.miui.home:21-24/3 视频:24-40/16 com.miui.home:40-52/5 视频:52-53/1 com.miui.home:53-70/5", Attention(rested), "and its time there ends with it");

            (double, string, string, string)[] before = [(20, "SCREEN_ON", "", ""), (20.5, "RESUMED", "video", "a")], after = [(150, "SCREEN_OFF", "", "")];
            Equal($"unobserved:0-10 screen_off:10-20 active:20-150 screen_off:150-200 unobserved:200-{end}",
                Presence(Phone("update", (10, 100, null, before), (120, 200, "complete", after))), "an update of the app leaves no gap");
            Equal($"unobserved:0-10 screen_off:10-20 active:20-100 unobserved:100-120 active:120-150 screen_off:150-200 unobserved:200-{end}",
                Presence(Phone("paused", (10, 100, null, before), (120, 200, "interrupted", after))), "a pause does");
            Equal($"unobserved:0-10 screen_off:10-20 active:20-100 unobserved:100-110 active:110-150 screen_off:150-200 unobserved:200-{end}",
                Presence(Phone("late", (10, 100, null, before), (120, 200, "retention_uncertain", [(110, "SCREEN_ON", "", ""), .. after]))), "read too late, the log is complete only from its first event on");

            // The window of a remote desktop client shows a computer, whoever is at the phone meanwhile.
            var desk = new Store(Path.Combine(root, "beside"));
            var now = from + 20 * minute;
            using (var desktop = new SegmentStreamWriter(desk.Root, DesktopSchema.For("windows"), "fixture", clockUtcMs: () => now))
            {
                desktop.Run(r =>
                {
                    r.WriteState("process", "p", "set", now, "snapshot", Fields(("app_id", "rfbdesk.exe"), ("app_name", "OrchardScreen")));
                    r.WriteState("focus", "", "set", now, "snapshot", Fields(("process", "p")));
                    return r.WriteState("system", "", "set", now, "snapshot", Fields(("afk_state", "active")));
                });
                now += 30 * minute;
                desktop.Run(r => r.WriteState("system", "", "set", now, "afk", Fields(("afk_state", "idle"))));
            }
            foreach (var path in Directory.GetFiles(desk.Root, "*.sqlite", SearchOption.AllDirectories))
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE _segment SET platform='windows',hardware_uuid='W',machine_guid=NULL";
                cmd.ExecuteNonQuery();
            }
            foreach (var file in Directory.GetFiles(Path.Combine(root, "on"), "*", SearchOption.AllDirectories))
            {
                var copy = Path.Combine(desk.Root, Path.GetRelativePath(Path.Combine(root, "on"), file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                if (!File.Exists(copy)) File.Copy(file, copy);
            }
            var both = DayQuery.Read(desk, day).Devices.ToArray();
            Check(both.Length == 2 && both.Single(d => d.HasDesktop).Summary is { Remote: 0, Active: 30 * minute } alone && alone.Attention.All(a => a.Remote == null) &&
                EventQuery.Read(desk, day, [], ["attention"], null).All(e => e.Data["remote"] == null), "a phone in use is not what a remote window shows");
            return usual;
        }

        static void Equal<T>(T expected, T actual, string message) => Check(Equals(expected, actual), $"{message}: expected {expected}, got {actual}");
    }
}
