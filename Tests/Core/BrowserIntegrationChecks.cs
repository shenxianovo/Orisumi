using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Orisumi.Collectors.Browser;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Schemas;
using Orisumi.Core;
using Orisumi.Query;

internal static partial class BrowserIntegrationChecks
{
    internal static async Task Run(string[] args)
    {
        if (args.Length > 1) throw new ArgumentException("Provide at most one Native AOT host executable.");
        if (args.Length == 1)
        {
            Fixture.Executable = Path.GetFullPath(args[0]);
            Fixture.HostIdentity = (await ProgramDescription.Read(Fixture.Executable, [], default)).Identity;
        }

        WriterFailure();
        WriterCancellation();
        await ExtensionIdentity();
        await EdgeCapture();
        await RejectedDelivery();
        await TabFocus();
        await Tabs();
        await BookmarksAndDownloads();
        await XLocalCapture();
        await XFieldProgress();
        await XResponseOrder();
        await XAudience();
        await BilibiliSignals();
        await BilibiliFacts();
        await BilibiliRollover();
        await XInteractions();
        await XTextRollover();
        await XArticleBackfill();
        await XLists();
        await XDiagnostics();
        await XOptionalSchema();
        XUndecodableSchema();
        await XRejectedSession();
        XDriftTransaction();
        await History();
        await HistoryRollover();
        await Timeout();
        await CorruptDatabase();
        await WebSockets();
        await Termination();
        Console.WriteLine("Browser capture integration checks passed.");
    }

    static void WriterFailure()
    {
        using var fixture = new Fixture();
        using var writer = new SegmentStreamWriter(fixture.Store, BrowserSchema.Schema, "fixture");
        using var db = fixture.Database();
        Execute(db, """
            CREATE TRIGGER fail_diagnostic BEFORE INSERT ON _coverage
            BEGIN SELECT RAISE(ABORT,'diagnostic write failed'); END
            """);
        try
        {
            writer.Run(r => r.WriteEvent("visit", 1, new Dictionary<string, object?>()));
            throw new Exception("The failed round returned success");
        }
        catch (SqliteException error) when (error.Message.Contains("NOT NULL constraint failed: visit.browser")) { }
        Equal(null, writer.Run(r => r.GetProgress("marker")), "the next round can succeed");
        Execute(db, "DROP TRIGGER fail_diagnostic");
    }

    static void WriterCancellation()
    {
        using var fixture = new Fixture();
        using (var writer = new SegmentStreamWriter(fixture.Store, BrowserSchema.Schema, "fixture"))
        {
            try
            {
                writer.Run<int>(r =>
                {
                    r.SetProgress("cancelled", "1");
                    throw new OperationCanceledException();
                });
            }
            catch (OperationCanceledException) { }
        }
        using var db = fixture.Database();
        Equal(0L, Value(db, "SELECT count(*) FROM _progress"), "cancelled work rolls back");
        Equal(0L, Value(db, "SELECT count(*) FROM _coverage"), "cancellation records no read failure");
        Equal("completed", Value(db, "SELECT stop_reason FROM _runs"), "shutdown closes the run");
    }

    static async Task ExtensionIdentity()
    {
        using var fixture = new Fixture();
        var receiverIdentity = Fixture.HostIdentity;
        const string oldIdentity = "dev+old";
        foreach (var protocol in new int?[] { null, 1, 2, 4 })
        {
            await using var rejected = await fixture.Connect(expectedOk: false, configureOpen: open =>
            {
                if (protocol == null) open.Remove("protocol");
                else open["protocol"] = protocol.Value;
            });
            Equal(3, rejected.OpenReply["protocol"]?.GetValue<int>(), "host reports the required protocol");
            Equal("browser protocol mismatch", rejected.OpenReply["error"]?.GetValue<string>(), "reject incompatible browser protocol");
            Equal(true, rejected.OpenReply["reload"]?.GetValue<bool>(), "incompatible protocol requests reload");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await rejected.ExpectClose(deadline.Token);
            Equal(0, fixture.Paths.Length, "protocol mismatch opens no browser database");
        }
        foreach (var invalid in new string?[] { null, "", " " })
        {
            await using var rejected = await fixture.Connect(expectedOk: false, configureOpen: open =>
            {
                if (invalid == null) open.Remove("extensionIdentity");
                else open["extensionIdentity"] = invalid;
            });
        }
        foreach (var invalid in new string?[] { null, "", "Edge", "edge/", "firefox" })
        {
            await using var rejected = await fixture.Connect(expectedOk: false, configureOpen: open =>
            {
                if (invalid == null) open.Remove("browser");
                else open["browser"] = invalid;
            });
            Equal("invalid browser connection identity", rejected.OpenReply["error"]?.GetValue<string>(), "invalid browser name");
        }
        foreach (var (identity, reload) in new[] { (receiverIdentity, false), (oldIdentity, true) })
        {
            await using var port = await fixture.Connect(profile: Guid.NewGuid(), configureOpen: open => open["extensionIdentity"] = identity);
            Equal(3, port.OpenReply["protocol"]?.GetValue<int>(), "open confirms the browser protocol");
            Equal(receiverIdentity, port.OpenReply["receiverIdentity"]?.GetValue<string>(), "open reports the receiver identity");
            Equal(reload, port.OpenReply["reload"]?.GetValue<bool>(), "open requests reload only for a known mismatch");
        }
        using var db = fixture.Database();
        Equal(receiverIdentity, Value(db, "SELECT json_extract(config_json,'$.extensionIdentity') FROM _runs WHERE run=1"), "matching identity is recorded");
        Equal(oldIdentity, Value(db, "SELECT json_extract(config_json,'$.extensionIdentity') FROM _runs WHERE run=2"), "mismatched identity is recorded");
        Equal(2L, Value(db, "SELECT count(*) FROM _runs"), "invalid identities do not open a run");
        Equal(1L, Value(db, "SELECT COUNT(*) FROM _coverage WHERE evidence='extension_identity_mismatch'"),
            "only the mismatched run has a coverage gap");
        Equal(2L, Value(db, "SELECT run FROM _coverage WHERE evidence='extension_identity_mismatch'"), "gap identifies the run");
        Equal($"extension={oldIdentity}, receiver={receiverIdentity}",
            Value(db, "SELECT detail FROM _coverage WHERE evidence='extension_identity_mismatch'"), "gap explains both identities");
        Console.WriteLine("PASS: extension identity negotiation, run identity and mismatch coverage");
    }

    static async Task EdgeCapture()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect(configureOpen: open => open["browser"] = "edge");
        await port.Deliver(1, "tabs", "snapshot", JsonNode.Parse("""
            {"windows":[{"id":1}],"tabs":[{"id":7,"windowId":1,"active":true}],"focusedWindowId":1}
            """)!);
        await port.Deliver(2, "downloads", "snapshot", JsonNode.Parse("""[{"id":2,"state":"complete"}]""")!);
        await port.Deliver(3, "bookmarks", "snapshot", JsonNode.Parse("""[{"id":"3","title":"Edge"}]""")!);
        var range = (await port.Exchange(new JsonObject { ["type"] = "history_poll" }))["history"]!;
        range["pages"] = JsonNode.Parse("""
            [{"url":"https://example.test","title":"Edge","visits":[{"visitId":"4","visitTime":1000,"isLocal":true}]},
             {"url":"https://x.com/me/likes","visits":[{"visitId":"5","visitTime":1000,"isLocal":true}]},
             {"url":"https://www.bilibili.com/history","visits":[{"visitId":"6","visitTime":1000,"isLocal":true}]}]
            """);
        await port.Deliver(4, "history", "range", range);
        using var db = fixture.Database();
        long sequence = 4;
        foreach (var (site, tabId, url) in new[] { ("x", 8, "https://x.com/me/likes"), ("bilibili", 9, "https://www.bilibili.com/history") })
        {
            var tab = new JsonObject { ["tabId"] = tabId };
            await port.Deliver(++sequence, "tabs", "tab_created",
                new JsonObject { ["id"] = tabId, ["windowId"] = 1, ["active"] = false, ["url"] = url }, observedAt: 900);
            await port.Deliver(++sequence, "tabs", "collector_tab", tab, observedAt: 901);
            await port.Deliver(++sequence, "tabs", "collector_tab", tab, observedAt: 902);
            Equal(fixture.Tab(tabId), Value(db, "SELECT tab FROM collector_tab ORDER BY seq DESC LIMIT 1"),
                $"{site} collector tab is marked before the sync finishes");
            Check(!BrowserQuery.Visits(new Store(fixture.Store), new(TimeZoneInfo.Utc, 0, 2000)).Any(v => v.Value.Url == url),
                $"{site} collector visits are filtered while the tab is still open");
            await port.Deliver(++sequence, "tabs", "tab_removed", tab, observedAt: 1100);

            var syncId = Guid.NewGuid();
            var sync = new JsonObject
            {
                ["syncId"] = syncId, ["trigger"] = "alarm", ["startedAt"] = 900, ["endedAt"] = 1100, ["result"] = "empty"
            };
            var version = Value(db, "SELECT write_version FROM _segment");
            var confirmed = Value(db, "SELECT confirmed_until_at FROM _runs WHERE stopped_at IS NULL");
            await port.Deliver(++sequence, site, "sync", sync);
            await port.Deliver(++sequence, site, "sync", sync);
            using var stream = fixture.Database(fixture.SitePath(site));
            Equal(syncId.ToString(), Value(stream, "SELECT group_concat(sync_id) FROM sync"), $"{site} stores only its own completion once");
            Equal(version, Value(db, "SELECT write_version FROM _segment"), $"{site} sync leaves browser version unchanged");
            Equal(confirmed, Value(db, "SELECT confirmed_until_at FROM _runs WHERE stopped_at IS NULL"), $"{site} sync leaves browser run unchanged");
        }

        var prefix = $"edge/{fixture.Hello.ProfileId}/";
        Equal("edge", Value(db, "SELECT browser FROM browser"), "Edge browser session");
        Equal(fixture.SessionKey, Value(db, "SELECT key FROM browser"), "Edge session key");
        Equal(fixture.Tab(7), fixture.FocusedTab(), "Edge focused tab belongs to this session");
        Equal(fixture.Tab(7), Value(db, "SELECT key FROM tab ORDER BY seq LIMIT 1"), "Edge tab key");
        Equal(prefix + "2", Value(db, "SELECT key FROM download"), "Edge download key");
        Equal(prefix + "3", Value(db, "SELECT key FROM bookmark"), "Edge bookmark key");
        Equal(prefix + "https://example.test", Value(db, "SELECT key FROM page"), "Edge page key");
        Equal("edge", Value(db, "SELECT browser FROM page"), "Edge history page");
        Equal("edge", Value(db, "SELECT browser FROM visit WHERE visit_id='4'"), "Edge history visit");
        foreach (var source in new[] { "browser", "x", "bilibili" })
        {
            using var stream = fixture.Database(fixture.SitePath(source));
            Equal("edge", Value(stream, "SELECT json_extract(config_json,'$.browser') FROM _runs"), $"{source} Edge run");
        }
        var visit = BrowserQuery.Visits(new Store(fixture.Store), new(TimeZoneInfo.Utc, 0, 2000)).Single();
        Equal("edge", visit.Value.Browser, "Edge visit after excluding both collector tabs");
        Equal("https://example.test", visit.Value.Url, "preserve unrelated simultaneous visit");
        using var replica = new Fixture();
        var copy = Path.Combine(replica.Store, Path.GetRelativePath(fixture.Store, fixture.SitePath("browser")));
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        using (var destination = new SqliteConnection($"Data Source={copy};Pooling=False"))
        {
            destination.Open();
            db.BackupDatabase(destination);
        }
        var local = BrowserQuery.Visits(new Store(replica.Store), new(TimeZoneInfo.Utc, 0, 2000)).Single();
        Equal(visit.Value, local.Value, "a browser-only replica excludes both collector tabs");
        Equal(2L, Value(db, "SELECT count(*) FROM collector_tab"), "one marker per opened tab");
        Console.WriteLine("PASS: Edge browser facts and site run configuration");
    }

    static async Task RejectedDelivery()
    {
        using var fixture = new Fixture();
        var malformed = JsonNode.Parse("""{"tabId":4,"change":{"title":"discard me"}}""")!;
        await using (var port = await fixture.Connect())
        {
            var rejected = await port.Deliver(1, "tabs", "unknown_event", malformed);
            Equal(true, rejected["rejected"]?.GetValue<bool>(), "permanent failure acknowledges the queue head");
        }
        await using (var port = await fixture.Connect())
        {
            var replay = await port.Deliver(1, "tabs", "unknown_event", malformed, fragmented: true);
            Equal(true, replay["rejected"]?.GetValue<bool>(), "lost rejection ACK can be replayed");
            using var db = fixture.Database();
            Equal(null, Value(db, "SELECT confirmed_until_at FROM _runs WHERE run=2"), "replaying a rejected delivery does not advance confirmed_until_at");
            using (var busy = db.BeginTransaction())
            {
                var retry = await port.Deliver(2, "tabs", "snapshot", JsonNode.Parse("""{"tabs":[],"windows":[]}""")!, expectedOk: false);
                Equal(null, retry["sequence"], "SQLite busy does not acknowledge the delivery");
                busy.Rollback();
            }
            await port.Deliver(2, "tabs", "snapshot", JsonNode.Parse("""{"tabs":[],"windows":[]}""")!);
            Equal(1L, Value(db, "SELECT COUNT(*) FROM rejected_delivery"), "rejection is idempotent across reconnects");
            Equal("discard me", Value(db, "SELECT json_extract(payload_json,'$.data.change.title') FROM rejected_delivery"),
                "original delivery remains available");
            Equal("invalid tab event", Value(db, "SELECT error FROM rejected_delivery"), "original error is recorded");
            Equal(1L, Value(db, "SELECT COUNT(*) FROM _coverage WHERE scope='tabs' AND evidence='delivery_rejected'"),
                "rejection is visible as a gap");
            Equal(2L, Value(db, "SELECT json_extract(value_json,'$.sequence') FROM _progress WHERE scope LIKE 'delivery:%'"), "valid delivery after rejection commits");
            Execute(db, """
                CREATE TRIGGER fail_reject BEFORE INSERT ON rejected_delivery
                BEGIN SELECT RAISE(ABORT,'fixture cannot persist the rejection'); END
                """);
            await port.Deliver(3, "tabs", "unknown_event", malformed, expectedOk: false);
            Equal(2L, Value(db, "SELECT json_extract(value_json,'$.sequence') FROM _progress WHERE scope LIKE 'delivery:%'"), "rejection is not confirmed until its evidence commits");
            Execute(db, "DROP TRIGGER fail_reject");

            var format = await port.Deliver(3, "tabs", "tab_updated", JsonNode.Parse("""{"tabId":4.5,"change":{}}""")!);
            Equal(true, format["rejected"]?.GetValue<bool>(), "invalid Chrome integer is permanently rejected");
            var json = await port.Exchange(new JsonObject { ["type"] = "delivery", ["sequence"] = 4, ["scope"] = "tabs", ["browserSession"] = 123 });
            Equal(true, json["rejected"]?.GetValue<bool>(), "invalid envelope field type is permanently rejected");
            Equal(4L, json["sequence"]?.GetValue<long>(), "JSON deserialization failure acknowledges the exact sequence");
            await port.Deliver(5, "downloads", "read_failed", JsonValue.Create("fixture search failed"));
            Equal("downloads:fixture search failed", Value(db, "SELECT scope || ':' || detail FROM _coverage WHERE mode='read' ORDER BY seq DESC LIMIT 1"),
                "an extension read failure keeps its scope apart from the error");
            Equal(1L, Value(db, "SELECT COUNT(*) FROM _coverage WHERE scope='downloads' AND evidence='read_failed'"),
                "the read failure shows on its scope's coverage");
            var invalidTab = await port.Deliver(6, "tabs", "collector_tab", new JsonObject { ["tabId"] = -1 });
            Equal(true, invalidTab["rejected"]?.GetValue<bool>(), "collector tabs require a nonnegative ID");
            var previousSession = Guid.NewGuid();
            await port.Exchange(new JsonObject {
                ["type"] = "delivery", ["sequence"] = 7, ["scope"] = "tabs", ["kind"] = "collector_tab",
                ["browserSession"] = previousSession, ["observedAtUtcMs"] = 1007, ["data"] = new JsonObject { ["tabId"] = 0 }
            });
            Equal($"{fixture.Hello.ProfileId}/{previousSession}/t/0", Value(db, "SELECT tab FROM collector_tab"),
                "recovered collector tab belongs to the delivery session");
        }
        Console.WriteLine("PASS: permanent delivery rejection is durable, duplicate-safe and unblocks later deliveries; busy is retryable");
    }

    static async Task Tabs()
    {
        using var fixture = new Fixture();
        var initial = JsonNode.Parse("""
            {"windows":[{"id":1,"focused":true},{"id":2,"focused":false}],
             "tabs":[{"id":4,"windowId":1,"active":true,"url":"https://example.test","title":"A"},
                     {"id":5,"windowId":2,"active":true,"url":"https://other.test","title":"Other"}],
             "focusedWindowId":1}
            """)!;
        var toB = JsonNode.Parse("""{"tabId":4,"change":{"title":"B"}}""")!;
        var toA = JsonNode.Parse("""{"tabId":4,"change":{"title":"A"}}""")!;

        await using (var port = await fixture.Connect())
        {
            await port.Deliver(1, "tabs", "snapshot", initial);
            await port.Deliver(2, "tabs", "tab_updated", toB);
        }
        using var db = fixture.Database();
        Equal(1L, Value(db, "SELECT count(DISTINCT obs) FROM (SELECT obs FROM browser WHERE at=1001 UNION ALL SELECT obs FROM window WHERE at=1001 UNION ALL SELECT obs FROM tab WHERE at=1001)"),
            "tabs snapshot shares one obs across browser, window and tab");
        Equal(1L, Value(db, "SELECT count(*) FROM _coverage WHERE scope='tabs' AND evidence='complete' AND start_at=1001"),
            "tabs snapshot emits one coverage completion row");
        Equal("completed", Value(db, "SELECT stop_reason FROM _runs"), "WebSocket close confirms the stop");
        Equal(1L, Value(db, """
            SELECT COUNT(*) FROM _runs WHERE stopped_at >= confirmed_until_at
            AND confirmed_until_at >= started_at AND error IS NULL
            """), "run start, progress and end");
        await using (var port = await fixture.Connect())
        {
            await port.Deliver(2, "tabs", "tab_updated", toB);
            await port.Deliver(3, "tabs", "tab_updated", toA);
            await port.Deliver(2, "tabs", "tab_updated", toB);
            Equal("A,B,A", Value(db, """
                SELECT group_concat(title,',' ORDER BY seq) FROM tab WHERE key LIKE '%/t/4'
                """), "transitions survive, even when a committed ACK was lost");

            await port.Deliver(4, "tabs", "snapshot", initial);
            await port.Deliver(5, "tabs", "snapshot", initial);
            await port.Deliver(6, "tabs", "tab_updated", toA);
            Equal(0L, Value(db, "SELECT COUNT(*) FROM tab WHERE at IN (1005,1006)"), "new run baseline, then stationary snapshots and events do not write");
            Equal(0L, Value(db, "SELECT COUNT(*) FROM _coverage WHERE evidence='reconciliation_changed'"), "identical snapshot does not create a gap");

            await port.Deliver(7, "tabs", "window_focus_changed", JsonNode.Parse("""{"windowId":2}""")!);
            Equal(fixture.Tab(5), fixture.FocusedTab(), "switching windows uses that window's last active tab");
            await port.Deliver(8, "tabs", "tab_detached", JsonNode.Parse("""{"tabId":4,"oldWindowId":1,"oldPosition":0}""")!);
            Equal("", fixture.Latest("tab")[fixture.Tab(4)].Values["window"], "detached tab has no window");
            await port.Deliver(9, "tabs", "tab_attached", JsonNode.Parse("""{"tabId":4,"newWindowId":1,"newPosition":0}""")!);
            await port.Deliver(10, "tabs", "tab_activated", JsonNode.Parse("""{"tabId":4,"windowId":1}""")!);
            var corrected = initial.DeepClone();
            corrected["tabs"]![0]!["title"] = "Missed title";
            corrected["focusedWindowId"] = 2;
            await port.Deliver(11, "tabs", "snapshot", corrected, fragmented: true);
            await port.Deliver(12, "tabs", "snapshot", corrected);
            Equal("Missed title", fixture.Latest("tab")[fixture.Tab(4)].Values["title"], "corrects the missed title event");
            Equal(1L, Value(db, "SELECT COUNT(*) FROM _coverage WHERE evidence='reconciliation_changed'"), "one gap per inconsistent snapshot");
            Equal(1L, Value(db, "SELECT count(*) FROM tab WHERE at=1011 AND title='Missed title' AND window IS NULL"),
                "reconciliation corrects the changed field only");
            Equal(2L, Value(db, "SELECT count(*) FROM tab WHERE at=1004 AND run=2"), "fresh initial values for both tabs after reconnect");
            Equal(1005L, Value(db, "SELECT start_at FROM _coverage WHERE evidence='reconciliation_changed' AND end_at=1011"),
                "the gap starts at the last matching snapshot");
            Equal(0L, Value(db, "SELECT COUNT(*) FROM page"), "tab updates do not write history titles");
            Equal(1L, Value(db, "SELECT COUNT(*) FROM _runs WHERE stopped_at IS NULL"), "one open run regardless of message count");
        }
        Equal(2L, Value(db, "SELECT COUNT(*) FROM _runs WHERE stop_reason='completed'"), "two connections produce two ended runs");
        Equal(1L, Value(db, "SELECT COUNT(DISTINCT key) FROM tab WHERE key LIKE '%/t/4'"), "reconnect keeps the Chrome session identity");
        Equal(0L, Value(db, "SELECT COUNT(*) FROM pragma_foreign_key_check"), "all browser facts reference existing identities");
        await using (var next = await fixture.Connect(sessionId: Guid.NewGuid()))
        {
            await next.Deliver(13, "tabs", "snapshot", initial);
            foreach (var kind in new[] { "browser", "window", "tab" })
                Equal(0, fixture.Latest(kind).Keys.Count(k => k.StartsWith(fixture.SessionKey + "/", StringComparison.Ordinal) || k == fixture.SessionKey),
                    $"new session closes previous {kind} identities");
        }
        Console.WriteLine("PASS: tab A→B→A, stationary observations, replay across connections, focus, reconciliation and WebSocket close");
    }

    static async Task TabFocus()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect();
        using var db = fixture.Database();
        var snapshot = JsonNode.Parse("""
            {"windows":[{"id":1},{"id":2}],"focusedWindowId":1,
             "tabs":[{"id":10,"windowId":1,"active":true},{"id":20,"windowId":2,"active":true},
                     {"id":21,"windowId":2,"active":false}]}
            """)!;
        await port.Deliver(1, "tabs", "snapshot", snapshot);
        snapshot["focusedWindowId"] = 2;
        snapshot["tabs"]![1]!["active"] = false;
        snapshot["tabs"]![2]!["active"] = true;
        await port.Deliver(2, "tabs", "snapshot", snapshot);
        Equal(fixture.Tab(21), fixture.FocusedTab(), "focus follows the newly active tab in the newly focused window");
        Equal(1L, Value(db, "SELECT count(*) FROM window WHERE at=1002 AND active_tab LIKE '%/t/21'"),
            "the same snapshot records the active-tab transition");

        await port.Deliver(3, "tabs", "window_focus_changed", JsonNode.Parse("""{"windowId":3}""")!);
        Equal(null, fixture.FocusedTab(), "focused window's active tab is unknown");
        snapshot["focusedWindowId"] = 3;
        snapshot["windows"]!.AsArray().Add(JsonNode.Parse("""{"id":3}"""));
        await port.Deliver(4, "tabs", "snapshot", snapshot);
        Equal("", fixture.FocusedTab(), "complete snapshot of a window without tabs records known empty");
        await port.Deliver(5, "tabs", "window_focus_changed", new JsonObject());
        Equal(true, fixture.Latest("browser").Single().Value.Unknown.Contains("focused_window"), "missing focus field records unknown");
        Equal(null, fixture.FocusedTab(), "unknown window yields unknown foreground tab");
        await port.Deliver(6, "tabs", "window_focus_changed", JsonNode.Parse("""{"windowId":null}""")!);
        Equal("", fixture.FocusedTab(), "explicit no-window notification records known empty");

        await port.Deliver(7, "tabs", "window_focus_changed", JsonNode.Parse("""{"windowId":2}""")!);
        await port.Deliver(8, "tabs", "tab_detached", JsonNode.Parse("""{"tabId":21,"oldWindowId":2}""")!);
        Equal(null, fixture.FocusedTab(), "detaching the active tab makes its replacement unknown");
        Console.WriteLine("PASS: foreground focus is derived at observation boundaries with distinct unknown and empty states");
    }

    static async Task BookmarksAndDownloads()
    {
        using var fixture = new Fixture();
        JsonNode tree;
        JsonArray full;
        await using (var port = await fixture.Connect())
        {
            using var db = fixture.Database();
            tree = JsonNode.Parse("""
                [{"id":"0","title":""},{"id":"1","parentId":"0","title":"Bookmarks bar"},
                 {"id":"2","parentId":"0","title":"Other bookmarks"},
                 {"id":"3","parentId":"1","title":"A","url":"https://example.test","dateAdded":1770000000000}]
                """)!;
            await port.Deliver(1, "bookmarks", "snapshot", tree);
            await port.Deliver(2, "bookmarks", "changed", JsonNode.Parse("""{"id":"3","change":{"title":"B"}}""")!);
            await port.Deliver(3, "bookmarks", "changed", JsonNode.Parse("""{"id":"3","change":{"title":"A"}}""")!);
            await port.Deliver(4, "bookmarks", "moved", JsonNode.Parse("""{"id":"3","parentId":"1","index":2}""")!);
            await port.Deliver(5, "bookmarks", "moved", JsonNode.Parse("""{"id":"3","parentId":"2","index":0}""")!);
            tree[3]!["parentId"] = "2";
            await port.Deliver(6, "bookmarks", "snapshot", tree);
            Equal(7L, Value(db, "SELECT COUNT(*) FROM bookmark"), "unchanged tree and same-parent move do not create facts");
            Equal("A,B,A", Value(db, """
                SELECT group_concat(title,',' ORDER BY seq) FROM bookmark WHERE key LIKE '%/3'
                """), "bookmark title A→B→A");
            tree[3]!["dateLastUsed"] = 1770000060000L;
            await port.Deliver(7, "bookmarks", "snapshot", tree);
            Equal(0L, Value(db, "SELECT COUNT(*) FROM _coverage WHERE evidence='reconciliation_changed'"), "last-use information is expected from polling");
            Equal(fixture.Item("2"), fixture.Latest("bookmark")[fixture.Item("3")].Values["parent"], "bookmark location stores only the parent");
            await port.Deliver(8, "bookmarks", "removed", JsonNode.Parse("""{"id":"2"}""")!);
            Equal(2, fixture.Latest("bookmark").Count, "folder removal applies to known descendants");

            var item = JsonNode.Parse("""
                {"id":12,"incognito":false,"url":"https://example.test/file","finalUrl":"https://example.test/file",
                 "startTime":"2026-02-02T02:40:00.000Z","filename":"/tmp/A","mime":"text/plain","totalBytes":100,"state":"in_progress"}
                """)!;
            await port.Deliver(9, "downloads", "created", item);
            await port.Deliver(10, "downloads", "changed", JsonNode.Parse("""{"id":12,"filename":{"previous":"/tmp/A","current":"/tmp/B"}}""")!);
            await port.Deliver(11, "downloads", "changed", JsonNode.Parse("""{"id":12,"filename":{"previous":"/tmp/B","current":"/tmp/A"}}""")!);
            var done = JsonNode.Parse("""
                {"id":12,"state":{"previous":"in_progress","current":"complete"},
                 "endTime":{"current":"2026-02-02T02:40:05.000Z"}}
                """)!;
            await port.Deliver(12, "downloads", "changed", done);
            await port.Deliver(13, "downloads", "changed", done);
            var download = fixture.Latest("download").Single().Value.Values;
            Equal("complete", download["state"], "completion state");
            Equal("/tmp/A", download["local_path"], "delta keeps filename");
            Equal(100L, download["total_bytes"], "delta keeps byte count");
            Equal(1L, Value(db, "SELECT count(*) FROM download WHERE state='in_progress' AND cleared='ended_at'"), "pending download has a cleared end time");
            Equal(3L, Value(db, "SELECT COUNT(*) FROM download WHERE local_path IS NOT NULL"), "download path A→B→A");
            Equal(2L, Value(db, "SELECT COUNT(*) FROM download WHERE state IS NOT NULL"), "state only changes on completion");
            Equal(1L, Value(db, "SELECT COUNT(*) FROM download WHERE mime_type IS NOT NULL"), "response fields stay independent");
            full = new JsonArray(item.DeepClone());
            full[0]!["state"] = "complete";
            full[0]!["endTime"] = "2026-02-02T02:40:05.000Z";
            await port.Deliver(14, "downloads", "snapshot", full);
            await port.Deliver(15, "downloads", "snapshot", full);
            Equal(4L, Value(db, "SELECT COUNT(*) FROM download"), "steady full download list does not duplicate observations");
            await port.Deliver(16, "downloads", "snapshot", new JsonArray());
            await port.Deliver(17, "downloads", "snapshot", new JsonArray());
            Equal(1L, Value(db, "SELECT COUNT(*) FROM _coverage WHERE scope='downloads' AND evidence='reconciliation_changed'"),
                "a missed removal is reconciled once");
            Equal(0, fixture.Latest("download").Count, "missing download is gone");
            Equal(1L, Value(db, "SELECT count(*) FROM download WHERE state='complete'"), "erasure preserves earlier facts");
            await port.Deliver(18, "downloads", "snapshot", full);
            tree.AsArray().RemoveAt(3);
            tree.AsArray().RemoveAt(2);
            await port.Deliver(19, "bookmarks", "snapshot", tree);
        }
        for (var reconnect = 0; reconnect < 2; reconnect++)
        {
            await using var next = await fixture.Connect();
            await next.Deliver(20 + reconnect * 2, "downloads", "snapshot", full);
            await next.Deliver(21 + reconnect * 2, "bookmarks", "snapshot", tree);
            using var db = fixture.Database();
            var run = 2 + reconnect;
            Equal(0L, Value(db, $"SELECT count(*) FROM download WHERE run={run}"), "unchanged downloads on reconnect");
            Equal(0L, Value(db, $"SELECT count(*) FROM bookmark WHERE run={run}"), "unchanged bookmarks on reconnect");
            Equal("bookmarks:complete,downloads:complete", Value(db, $"SELECT group_concat(scope||':'||evidence,',' ORDER BY scope) FROM _coverage WHERE run={run}"),
                "only snapshot completion is recorded for each scope on each reconnect");
        }
        Console.WriteLine("PASS: bookmark parent-only changes, download field groups and full-list reconciliation");
    }

    static async Task BilibiliSignals()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect();
        var schema = JsonNode.Parse("""
            {"schema":{"variants":[
                {"path":"endpoint","value":"x.new.endpoint","shape":{"request.bvid":"","code":0,"data":{},"data.pages":[]}},
                {"path":"endpoint","value":"x.web-interface.history.cursor","shape":{"code":0,"data":{}}},
                {"path":"data","value":"x.web-interface.history.cursor","shape":{"list":[],"new_field":""}},
                {"path":"item","value":"x.web-interface.history.cursor","shape":{"title":"","new_item":0}}
            ]}}
            """)!;
        await port.Deliver(1, "bilibili", "schema", schema);
        await port.Deliver(2, "bilibili", "schema", schema);
        var invalid = JsonNode.Parse("""
            {"schema":{"variants":[{"path":"endpoint","value":"NeverWritten","shape":{}},
                {"path":"private","value":"Unknown","shape":{"secret":"private"}}]}}
            """)!;
        foreach (var sequence in new[] { 3, 3, 4 })
        {
            var reply = await port.Deliver(sequence, "bilibili", "schema", invalid);
            Equal(true, reply["rejected"]?.GetValue<bool>(), "invalid Bilibili path rejects the whole delivery");
        }
        await port.Deliver(5, "bilibili", "diagnostic", JsonNode.Parse("""{"evidence":"schema_broken","reason":"hook"}""")!);
        using var db = fixture.Database(fixture.SitePath("bilibili"));
        Equal(1L, Value(db, """
            SELECT count(*) FROM _coverage WHERE scope='bilibili' AND mode='drift' AND evidence='unknown_variant' AND start_at=1001
            """), "undeclared endpoints report once");
        Equal(2L, Value(db, """
            SELECT count(*) FROM _coverage WHERE evidence='unknown_field' AND json_extract(detail,'$.fp') IN
             ('bilibili:field:data=x.web-interface.history.cursor.new_field','bilibili:field:item=x.web-interface.history.cursor.new_item')
            """), "captured data and item fields are checked separately");
        Equal("obj", Value(db, """
            SELECT json_extract(detail,'$.shape.data') FROM _coverage WHERE mode='drift'
                AND json_extract(detail,'$.fp')='bilibili:variant:endpoint=x.new.endpoint'
            """), "Bilibili endpoint shape");
        Equal(1L, Value(db, "SELECT count(*) FROM _coverage WHERE scope='bilibili' AND evidence='delivery_rejected'"),
            "rejected site deliveries are deduplicated by session");
        Equal(1L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='schema_broken' AND json_extract(detail,'$.fp')='bilibili:broken:hook'"),
            "Bilibili hook diagnostic");
        Equal(0L, Value(db, "SELECT count(*) FROM _coverage WHERE detail LIKE '%private%' OR detail LIKE '%NeverWritten%'"),
            "no partial or raw rejected Bilibili messages");
        using var browser = fixture.Database();
        Equal(0L, Value(browser, "SELECT count(*) FROM rejected_delivery"), "no rejected site payloads in browser facts");
        Console.WriteLine("PASS: Bilibili drift, deduplication, hook diagnostics and rejection");
    }

    static async Task BilibiliFacts()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect();
        long seq = 0;
        async Task Observe(string operation, int started, string json, bool replay = false, long? observedAt = null)
        {
            var data = JsonNode.Parse(json)!;
            data["account"] = "1";
            data["operation"] = operation;
            data["startedAt"] = started;
            var reply = await port.Deliver(++seq, "bilibili", "observation", data, observedAt: observedAt);
            Equal(null, reply["rejected"], $"accepted {operation}");
            if (replay) await port.Deliver(seq, "bilibili", "observation", data);
        }
        const string history = "x.web-interface.history.cursor";
        await Observe(history, 500, """
            {"list":"history","firstPage":true,"keys":["archive:8"],
             "users":[{"mid":"2","name":"author"}],"media":[{"media_key":"av:8","author_id":"2","tags":["song"],"duration_ms":20000}],
             "parts":[{"media_key":"av:8","cid":"33","page":1}],
             "history":[{"business":"archive","oid":"8","viewed_at":400,"media_key":"av:8","progress_ms":3,"finished":false,"device_type":3}]}
            """, replay: true);
        await Observe(history, 700, """{"history":[{"business":"archive","oid":"8","viewed_at":600,"finished":true}]}""", observedAt: 720);
        await Observe(history, 700, """{"history":[{"business":"archive","oid":"8","viewed_at":600,"progress_ms":9}]}""", observedAt: 710);
        await Observe(history, 650, """{"history":[{"business":"archive","oid":"8","viewed_at":600,"progress_ms":2}]}""");
        await Observe(history, 750, """{"history":[{"business":"archive","oid":"8","viewed_at":500,"progress_ms":8}]}""");
        await Observe("x.web-interface.archive.relation", 500, """
            {"engagements":[{"media_key":"av:8","attention":true,"liked":false,"coins":1,"favorited":false}]}
            """);
        await Observe("x.web-interface.archive.relation", 800, """{"engagements":[{"media_key":"av:8","liked":false}]}""");
        await Observe("x.web-interface.archive.like", 600, """
            {"engagements":[{"media_key":"av:8","liked":true}],"actions":[{"action":"like","media_key":"av:8"}]}
            """);
        await Observe("x.web-interface.coin.add", 810, """
            {"engagements":[{"media_key":"av:8","coin_delta":2},{"media_key":"av:9","coin_delta":1}],
             "actions":[{"action":"coin","media_key":"av:8","coins":2}]}
            """, replay: true);
        await Observe("x.web-interface.archive.relation", 800, """{"engagements":[{"media_key":"av:9","coins":0}]}""");
        await Observe("x.v3.fav.folder.created.list-all", 670, """{"folders":[{"folder_id":"4","name":"new","private":true}]}""");
        await Observe("x.v3.fav.folder.created.list-all", 600, """{"folders":[{"folder_id":"4","name":"old","private":false}]}""");
        await Observe("x.v3.fav.resource.deal", 810, """
            {"engagements":[{"media_key":"av:8","favorited":true}],
             "items":[{"media_key":"av:8","folder_id":"4","present":true},{"media_key":"av:8","folder_id":"5","present":true},
                      {"media_key":"av:8","folder_id":"6","present":false}],
             "actions":[{"action":"favorite","folder_id":"4","media_key":"av:8"},{"action":"favorite","folder_id":"5","media_key":"av:8"},
                        {"action":"unfavorite","folder_id":"6","media_key":"av:8"}]}
            """, replay: true);
        await Observe("x.v3.fav.resource.list", 801, """{"items":[{"media_key":"av:8","folder_id":"6","present":true,"favorited_at":500}]}""");
        await Observe("x.v3.fav.resource.list", 820, """{"items":[{"media_key":"av:8","folder_id":"4","present":true,"favorited_at":810}]}""");
        await Observe("x.relation.modify", 890, """{"follows":[{"target":"mid:2","present":false}]}""");
        await Observe("x.relation.followings", 845, """{"follows":[{"target":"mid:2","present":true,"followed_at":700}]}""");
        await Observe("x.msgfeed.reply", 900, """
            {"messages":[{"message_id":"7","kind":"reply","root_id":"","source_id":"9876543210987654321","source_text":"hi"}]}
            """);
        var playback = JsonNode.Parse("""
            {"account":"1","tab_id":12,"play_id":"00000000-0000-0000-0000-000000000001","media_key":"av:8",
             "started_at":300,"ended_at":800,"from_ms":0,"to_ms":750,"rate":1.5,"visible":true,"muted":false,"end":"lost"}
            """)!;
        await port.Deliver(++seq, "bilibili", "playback", playback);
        await port.Deliver(seq, "bilibili", "playback", playback);
        var sync = JsonNode.Parse("""
            {"syncId":"00000000-0000-0000-0000-000000000002","trigger":"manual","startedAt":500,"endedAt":900,"result":"risk_blocked"}
            """)!;
        var rejected = await port.Deliver(++seq, "x", "sync", sync);
        Equal(true, rejected["rejected"]?.GetValue<bool>(), "risk_blocked is specific to Bilibili");
        await port.Deliver(++seq, "bilibili", "sync", sync);
        sync["result"] = "failed";
        await port.Deliver(++seq, "bilibili", "sync", sync);

        var path = fixture.SitePath("bilibili");
        using var db = fixture.Database(path);
        Equal(0L, Value(db, "SELECT count(*) FROM _coverage"), "accepted Bilibili messages");
        Equal(0L, Value(db, "SELECT count(*) FROM history_item WHERE progress_ms=9"), "history breaks equal request time ties by observation");
        Equal("[600,700,720]", Value(db, "SELECT value_json FROM _progress WHERE scope LIKE 'viewed:%'"), "history keeps its full cursor");
        Equal(600L, Value(db, "SELECT requested_at FROM action WHERE action='like'"), "Bilibili action keeps its outer request start");
        Equal("400,600", Value(db, "SELECT group_concat(viewed_at,',' ORDER BY seq) FROM history_item"), "rewatch and stale history");
        Equal("progress_ms", Value(db, "SELECT unknown FROM history_item WHERE finished=1"), "finished without a position cannot retain the old progress");
        Equal(1L, Value(db, "SELECT count(*) FROM list_read WHERE keys_json='[\"archive:8\"]'"), "duplicate list delivery");
        Equal(1L, Value(db, "SELECT count(*) FROM media JOIN user USING(obs) JOIN part USING(obs) JOIN history_item USING(obs)"), "single observation");
        Equal("0", Value(db, "SELECT group_concat(liked) FROM engagement"), "unchanged newer like observation");
        Equal("1,2", Value(db, "SELECT group_concat(coins,',' ORDER BY seq) FROM engagement"), "coin deltas capped and unknown totals omitted");
        Equal(500L, Value(db, "SELECT requested_at FROM list_read"), "Bilibili list keeps its request start");
        Equal(800L, Value(db, "SELECT c.requested_at FROM _confirmed c JOIN engagement e ON e.seq=c.value_seq WHERE c.field='liked' AND liked=0"),
            "unchanged Bilibili field is confirmed");
        Equal("new", Value(db, "SELECT group_concat(name) FROM folder"), "folder respects request order");
        Equal(3L, Value(db, "SELECT count(*) FROM action WHERE folder_id IS NOT NULL"), "one action for each folder, even after replay");
        Equal(2L, Value(db, "SELECT count(*) FROM folder_item WHERE unknown='favorited_at'"), "new favorites have no source time");
        Equal(810L, Value(db, "SELECT favorited_at FROM folder_item WHERE favorited_at IS NOT NULL"), "only a newer list can supply the time");
        Equal("1,0", Value(db, "SELECT group_concat(present,',' ORDER BY seq) FROM follow WHERE key='1/mid:2'"), "relation uses known author");
        Equal("followed_at", Value(db, "SELECT cleared FROM follow WHERE present=0"), "unfollow clears the time");
        Equal("9876543210987654321", Value(db, "SELECT source_id FROM inbox_message WHERE key='1/reply/7'"), "message reply ID is exact");
        Equal(1L, Value(db, "SELECT count(*) FROM playback WHERE rate=1.5 AND cid IS NULL AND [end]='lost'"), "fractional playback and replay");
        Equal("risk_blocked", Value(db, "SELECT group_concat(result) FROM sync"), "sync completion wins over replayed interruption");
        await Observe("x.web-interface.archive.like.triple", 901, """
            {"engagements":[{"media_key":"av:88","favorited":true}],"actions":[{"action":"favorite","media_key":"av:88"}]}
            """);
        Equal("x.web-interface.archive.like.triple", Value(db, "SELECT operation FROM action WHERE media_key='av:88'"),
            "the original operation identifies a triple even when only one part succeeds");
        Equal("favorite", Value(db, "SELECT group_concat(action) FROM action WHERE media_key='av:88' AND folder_id IS NULL"),
            "a favorites-only triple records just the successful operation");
        await Observe("x.v3.fav.resource.list", 902, """{"items":[{"media_key":"av:8","folder_id":"4","present":true,"favorited_at":810}]}""");
        await Observe("x.v3.fav.folder.created.list-all", 903, """{"folders":[{"folder_id":"4","name":"new","private":true}]}""");
        await Observe("x.relation.modify", 904, """{"follows":[{"target":"mid:2","present":false}]}""");
        Equal("favorited_at,present", Value(db, "SELECT group_concat(field,',' ORDER BY field) FROM _confirmed WHERE requested_at=902"), "folder item confirmations");
        Equal("name,private", Value(db, "SELECT group_concat(field,',' ORDER BY field) FROM _confirmed WHERE requested_at=903"), "folder confirmations");
        Equal("followed_at,present", Value(db, "SELECT group_concat(field,',' ORDER BY field) FROM _confirmed WHERE requested_at=904"), "cleared time confirmation");
        Equal(0L, Value(db, "SELECT count(*) FROM _progress WHERE scope LIKE 'request:%'"), "no per-field progress for carried Bilibili values");
        var check = SegmentChecker.Check(path);
        Equal(true, check.Valid, string.Join(", ", check.Errors));

        await Observe("x.web-interface.archive.like", 910, """
            {"issues":[{"evidence":"action_failed","operation":"x.web-interface.archive.like","codes":[-101]}]}
            """);
        Equal("x.web-interface.archive.like codes=-101", Value(db, "SELECT detail FROM _coverage WHERE evidence='action_failed'"), "failure includes code");
        playback["bvid"] = "BV1xx411c7mD";
        playback["identity_issue"] = "part_conflict";
        playback["candidates"] = JsonNode.Parse("""
            {"route":{"bvid":"BV1xx411c7mD"},"player":{"aid":"8","cid":"9"},"click":{"aid":"8","cid":"10"}}
            """);
        await port.Deliver(++seq, "bilibili", "playback", playback);
        await port.Deliver(++seq, "bilibili", "playback", playback);
        Equal(2L, Value(db, """
            SELECT count(*) FROM playback WHERE bvid='BV1xx411c7mD' AND identity_issue='part_conflict'
              AND json_extract(identity_candidates_json,'$.player.cid')='9' AND cid IS NULL
            """), "each unresolved segment keeps the candidates");
        Equal(1L, Value(db, """
            SELECT count(*) FROM _coverage WHERE evidence='schema_broken' AND json_extract(detail,'$.path')='identity_unresolved.part_conflict'
              AND detail NOT LIKE '%BV1xx411c7mD%'
            """), "playback drift contains only the reason and is deduplicated");
        playback["candidates"]!["player"]!["url"] = "private";
        await port.Deliver(++seq, "bilibili", "playback", playback);
        Equal(1L, Value(db, "SELECT count(*) FROM playback WHERE identity_issue='part_conflict' AND identity_candidates_json IS NULL"),
            "a malformed candidate cannot leak or discard the segment");
        playback["bvid"] = "BV1xx411c7mD?private";
        Equal(true, (await port.Deliver(++seq, "bilibili", "playback", playback))["rejected"]?.GetValue<bool>(), "invalid BV");
        playback["bvid"] = "BV1xx411c7mD";
        playback["rate"] = 0;
        Equal(true, (await port.Deliver(++seq, "bilibili", "playback", playback))["rejected"]?.GetValue<bool>(), "zero playback speed rejected");
        var malformed = JsonNode.Parse("""
            {"operation":"x.v3.fav.resource.deal","account":"1","startedAt":1,"items":[{"folder_id":"4","media_key":"av:80","present":true}],
             "actions":[{"action":"favorite","media_key":"av:80"}],"schema":{"variants":[{"path":"endpoint","value":"NoPartial","shape":{}}]}}
            """)!;
        Equal(true, (await port.Deliver(++seq, "bilibili", "observation", malformed))["rejected"]?.GetValue<bool>(), "invalid action rejects response");
        Equal(0L, Value(db, "SELECT count(*) FROM folder_item WHERE media_key='av:80'"), "no partial facts");
        Equal(0L, Value(db, "SELECT count(*) FROM _coverage WHERE detail LIKE '%NoPartial%'"), "no partial signals");
        var oldFollow = JsonNode.Parse("""
            {"operation":"x.relation.modify","account":"1","startedAt":920,"follows":[{"target":"mid:2","following":true}]}
            """)!;
        Equal(true, (await port.Deliver(++seq, "bilibili", "observation", oldFollow))["rejected"]?.GetValue<bool>(),
            "legacy v4 follow lacks the v5 present field");
        Equal(0L, Value(db, "SELECT count(*) FROM follow WHERE requested_at=920"), "rejected v4 follow leaves no patch");
        Console.WriteLine("PASS: Bilibili request order, membership, history, actions, playback and sync recovery");
    }

    static async Task BilibiliRollover()
    {
        using var fixture = new Fixture();
        var comment = JsonNode.Parse("""
            {"account":"1","operation":"x.v2.reply.add","startedAt":500,"comments":[
                {"rpid":"9876543210987654321","oid":"8","oid_type":1,"media_key":"av:8","author_id":"1","root_id":"","parent_id":"","text":"original"}],
             "actions":[{"action":"comment","comment_id":"9876543210987654321","media_key":"av:8"}]}
            """)!;
        await using (var first = await fixture.Connect())
            await first.Deliver(1, "bilibili", "observation", comment);
        var future = DateTimeOffset.UtcNow.AddMonths(1).ToUnixTimeMilliseconds();
        using (var rotate = new SegmentStreamWriter(fixture.Store, BilibiliSchema.Schema, "fixture", clockUtcMs: () => future))
            rotate.Stop();
        await using (var next = await fixture.Connect())
        {
            await next.Deliver(1, "bilibili", "observation", comment);
            await next.Deliver(2, "bilibili", "observation", JsonNode.Parse("""
                {"account":"1","operation":"x.v2.reply.del","startedAt":900,"actions":[{"action":"comment_delete","comment_id":"9876543210987654321"}]}
                """)!);
            comment.AsObject().Remove("actions");
            await next.Deliver(3, "bilibili", "observation", comment);
        }
        var store = new Store(fixture.Store);
        var paths = store.LatestSegments("facts", "bilibili", store.FactStreams("bilibili").Single()).Select(s => s.Path).ToArray();
        Equal(true, paths.Length >= 2, "closed Bilibili segment");
        Equal("original", SegmentFolder.FoldLatest([paths.First()], "comment")["9876543210987654321"].Values["text"], "initial comment");
        Equal(0, SegmentFolder.FoldLatest(paths, "comment").Count, "deletion in a new segment survives late content");
        using var db = fixture.Database(paths.Last());
        Equal("gone", Value(db, "SELECT group_concat(op) FROM comment"), "one tombstone without a local baseline");
        Equal("comment_delete", Value(db, "SELECT group_concat(action) FROM action"), "lost acknowledgement replay after rollover is idempotent");
    }

    static async Task XInteractions()
    {
        using var fixture = new Fixture();
        var bookmark = JsonNode.Parse("""{"account":"17","viewer":{"id":"17"},"startedAt":1002,"action":"bookmark","postId":"123"}""")!;
        var page = JsonNode.Parse("""
            {"account":"17","viewer":{"id":"17","handle":"me"},"startedAt":1000,"posts":[
                {"id":"123","liked":true,"bookmarked":false,"content":{"author":{"id":"90","handle":"writer"},
                 "createdAt":500,"text":"full text","textComplete":true,"quotedId":"234","urls":["https://example.test/"]}},
                {"id":"234","content":{"text":"direct quote","textComplete":true,"quotedId":"345"}},
                {"id":"345","content":{"text":"indirect quote","textComplete":true}},
                {"id":"456","liked":false,"bookmarked":false,"reposted":false}]}
            """)!;
        await using (var port = await fixture.Connect())
        {
            await port.Deliver(1, "tabs", "snapshot", JsonNode.Parse("""{"tabs":[],"windows":[]}""")!);
            using var db = fixture.Database(fixture.XPath);
            Equal(1L, Value(db, "SELECT count(*) FROM _runs WHERE stopped_at IS NULL"), "X run opens even without X traffic");
            await port.Deliver(2, "x", "action", bookmark);
        }
        await using (var port = await fixture.Connect())
        {
            await port.Deliver(2, "x", "action", bookmark);
            await port.Deliver(5, "x", "page", page);
            await port.Deliver(6, "x", "page", page);
            await port.Deliver(7, "x", "page", JsonNode.Parse("""
                {"account":"44","viewer":{"id":"44"},"startedAt":1007,"posts":[{"id":"123","liked":true,"content":{"text":"full text","textComplete":true}}]}
                """)!);
            await port.Deliver(8, "x", "page", JsonNode.Parse("""
                {"account":"17","viewer":{"id":"17"},"startedAt":1008,"posts":[{"id":"123","liked":false,"content":{"text":"full…","textComplete":false,"lang":"en"}}]}
                """)!);
            // A tombstone contributes at most an ID, without flags or content.
            await port.Deliver(9, "x", "page", JsonNode.Parse("""{"account":"17","viewer":{"id":"17"},"startedAt":1009,"posts":[{"id":"123"}]}""")!);
            await port.Deliver(10, "x", "action", JsonNode.Parse("""
                {"account":"17","viewer":{"id":"17"},"startedAt":1010,"action":"repost","postId":"123","posts":[
                    {"id":"567","content":{"author":{"id":"17"},"createdAt":1009,"retweetOfId":"123","text":"RT","textComplete":true}}]}
                """)!);
            await port.Deliver(11, "x", "action", JsonNode.Parse("""{"account":"17","viewer":{"id":"17"},"startedAt":1011,"action":"unrepost","postId":"123"}""")!);
            await port.Deliver(12, "x", "action", JsonNode.Parse("""
                {"account":"17","viewer":{"id":"17"},"startedAt":1012,"action":"follow","user":{"id":"91","handle":"friend","name":"A friend"}}
                """)!);
            // The viewer's notifications load the same reply again on every visit.
            foreach (var sequence in new[] { 13, 14 })
                await port.Deliver(sequence, "x", "page", JsonNode.Parse("""
                    {"account":"17","viewer":{"id":"17"},"startedAt":1013,"posts":[{"id":"700","liked":false,"inbox":"reply",
                        "content":{"author":{"id":"92"},"text":"incoming","textComplete":true,"inReplyToId":"701"}},
                      {"id":"701","content":{"author":{"id":"17"},"text":"mine","textComplete":true}},
                      {"id":"702","content":{"author":{"id":"93"},"text":"unrelated","textComplete":true}}]}
                    """)!);
        }
        var path = fixture.XPath;
        var check = SegmentChecker.Check(path);
        Equal(true, check.Valid, string.Join(", ", check.Errors));
        using var x = fixture.Database(path);
        Equal(0L, Value(x, "SELECT count(*) FROM _coverage"), "valid X deliveries are accepted");
        Equal(1L, Value(x, "SELECT count(*) FROM engagement WHERE at=1005 AND liked=1 AND bookmarked IS NULL"),
            "a page requested at 1000 can establish a like but cannot undo the bookmark at 1002");
        Equal(5L, Value(x, "SELECT count(*) FROM engagement WHERE key='17/123'"), "stationary pages and replays add no transitions");
        Equal(0L, Value(x, "SELECT count(*) FROM engagement WHERE key='17/456'"), "all-negative feed entries have no history");
        var states = SegmentFolder.FoldLatest([path], "engagement");
        Equal(0L, states["17/123"].Values["liked"], "an explicit negative corrects a like removed on another device");
        Equal(1L, states["17/123"].Values["bookmarked"], "other flags survive a partial page");
        Equal(0L, states["17/123"].Values["reposted"], "unrepost clears only the repost flag");
        Equal(1L, states["44/123"].Values["liked"], "engagement is account scoped");
        Equal("17/700=reply", Value(x, "SELECT group_concat(key||'='||kind) FROM inbox_message"), "an incoming reply is recorded once");
        Equal("incoming,mine", Value(x, "SELECT group_concat(text,',' ORDER BY post_id) FROM tweet WHERE post_id LIKE '70_'"),
            "an incoming reply keeps its text and the post it answers");
        Equal("bookmark,repost,unrepost,follow", Value(x, "SELECT group_concat(action,',' ORDER BY seq) FROM action"),
            "confirmed operations survive reconnect once and page reads never invent actions");
        Equal("A friend", Value(x, "SELECT name FROM user JOIN action USING(user_id) WHERE action='follow'"), "follow target recorded");
        Equal(1L, Value(x, "SELECT count(*) FROM user WHERE key='17' AND handle='me'"), "viewer profile changes only once");
        Equal(1L, Value(x, "SELECT count(*) FROM tweet WHERE key='123' AND author_id='90' AND created_at=500 AND quoted_id='234'"),
            "initial content is shared between viewers");
        Equal(2L, Value(x, "SELECT count(*) FROM tweet WHERE key='123'"), "only the initial content and the language patch are written");
        Equal(1L, Value(x, "SELECT count(*) FROM tweet WHERE key='123' AND lang='en' AND text IS NULL AND text_complete IS NULL"),
            "even a truncated response can add missing metadata");
        var tweets = SegmentFolder.FoldLatest([path], "tweet");
        Equal("full text", tweets["123"].Values["text"], "truncation and tombstones cannot erase complete text");
        Equal("direct quote", tweets["234"].Values["text"], "direct quote preserved");
        Equal(false, tweets.ContainsKey("345"), "nested quotes outside the direct relationship are excluded");
        Equal("123", tweets["567"].Values["retweet_of_id"], "viewer's repost has its own publication time and identity");
        var repost = XQuery.Read(new Store(fixture.Store), new(TimeZoneInfo.Utc, 0, 2000)).Single(e => e.Value.Id == "567" && e.Value.Kind == "post");
        Equal("repost", repost.Value.Type, "repost type");
        Equal(true, repost.Value.Device != null, "confirmed repost identifies the local host");
        var actionSeq = (long)Value(x, "SELECT seq FROM action WHERE action='repost' AND post_id='123' AND repost_id='567'")!;
        Equal(true, repost.Stamp!.Observations.Any(s => s.Ref.Seq == actionSeq), "repost includes the action reference");
        Console.WriteLine("PASS: X field-level freshness, cross-device corrections, related content, actions and account isolation");
    }

    static async Task XLocalCapture()
    {
        using (var isolated = new Fixture())
        {
            await using var browser = await isolated.Connect();
            await browser.Deliver(1, "x", "page", JsonNode.Parse("""
                {"account":"7","viewer":{"id":"7"},"startedAt":5,"posts":[],"users":[{"id":"8","viewerFollows":true},{"id":"9","followsViewer":true}]}
                """)!, observedAt: 6);
            var onlyFollows = new Store(isolated.Store);
            Equal("8", XQuery.Snapshots(onlyFollows, "following").SingleOrDefault()?.User?.UserId,
                "a relationship-only page identifies the viewer without posts or profile counts");
            Equal("9", XQuery.Snapshots(onlyFollows, "followers").Single().User?.UserId, "incoming relationship keeps viewer identity");
        }
        using var other = new Fixture();
        string peerId;
        using (var peer = new SegmentStreamWriter(other.Store, XSchema.Schema, "peer"))
        {
            peerId = peer.StreamId;
            peer.Run(r =>
            {
                foreach (var (key, flag) in new[] { ("2/41", 0L), ("2/51", 1L) })
                    r.WriteState("engagement", key, "set", 11, "web", new Dictionary<string, object?> {
                        ["liked"] = flag, ["bookmarked"] = flag, ["requested_at"] = 10L });
                foreach (var (key, flag) in new[] { ("2/42", 0L), ("2/52", 1L) })
                    r.WriteState("follow", key, "set", 11, "web", new Dictionary<string, object?> {
                        ["present"] = flag, ["requested_at"] = 10L });
                r.WriteState("account_metrics", "2", "set", 11, "web", new Dictionary<string, object?> {
                    ["account"] = "2", ["followers"] = 6L, ["requested_at"] = 10L });
                r.WriteState("post_metrics", "45", "set", 11, "web", new Dictionary<string, object?> {
                    ["post_id"] = "45", ["like_count"] = 6L, ["requested_at"] = 10L });
                return r.WriteState("tweet", "53", "set", 11, "web", new Dictionary<string, object?> { ["author_id"] = "2" });
            });
        }

        async Task<string> Capture(int copyAfter)
        {
            using var fixture = new Fixture();
            var store = new Store(fixture.Store);
            await using var port = await fixture.Connect();
            void CopyAfter(int step)
            {
                if (copyAfter != step) return;
                var target = store.StreamDirectory("facts", "x", peerId);
                Directory.CreateDirectory(target);
                File.Copy(other.XPath, Path.Combine(target, Path.GetFileName(other.XPath)));
            }
            CopyAfter(0);
            await port.Deliver(1, "x", "page", JsonNode.Parse("""
                {"account":"2","startedAt":5,"viewer":{"id":"2","followers":5},"posts":[
                 {"id":"45","content":{"author":{"id":"2"},"text":"mine","textComplete":true,"metrics":{"likes":5}}},{"id":"41","liked":true,"bookmarked":true}],"users":[{"id":"42","viewerFollows":true}]}
                """)!, observedAt: 6);
            CopyAfter(1);
            await port.Deliver(2, "x", "page", JsonNode.Parse("""
                {"account":"2","startedAt":20,"viewer":{"id":"2","followers":5},"posts":[
                 {"id":"45","content":{"author":{"id":"2"},"text":"mine","textComplete":true,"metrics":{"likes":5}}},{"id":"41","liked":true,"bookmarked":true},{"id":"43","liked":false},{"id":"51","liked":false}],
                 "users":[{"id":"42","viewerFollows":true},{"id":"52","viewerFollows":false}]}
                """)!, observedAt: 21);
            await port.Deliver(3, "x", "list_read", JsonNode.Parse("""
                {"account":"2","viewer":{"id":"2"},"startedAt":10,"list":"likes","firstPage":true,"posts":[],"postIds":["43"]}
                """)!);
            await port.Deliver(4, "x", "people", JsonNode.Parse("""
                {"account":"2","viewer":{"id":"2"},"startedAt":21,"postId":"53","list":"likers","firstPage":true,"users":[{"id":"54"}]}
                """)!);
            await port.Deliver(5, "x", "page", JsonNode.Parse("""
                {"account":"2","viewer":{"id":"2"},"startedAt":22,"quoteId":"53","posts":[{"id":"55","content":{"author":{"id":"54"},"quotedId":"53","text":"q","textComplete":true}}]}
                """)!);
            await port.Deliver(6, "x", "people", JsonNode.Parse("""
                {"account":"2","viewer":{"id":"2"},"startedAt":23,"list":"following","firstPage":true,"users":[{"id":"80"}]}
                """)!);
            CopyAfter(6);
            var path = store.LatestSegments("facts", "x", store.ReadSegmentStreamId("facts", "x")!)[^1].Path;
            using var db = fixture.Database(path);
            Equal(0L, Value(db, "SELECT count(*) FROM engagement WHERE key='2/51'"), "a peer like does not make a stranger known");
            Equal(0L, Value(db, "SELECT count(*) FROM follow WHERE key='2/52'"), "a peer follow does not make a stranger known");
            Equal(0L, Value(db, "SELECT count(*) FROM people_read WHERE post_id='53'"), "peer author cannot establish ownership");
            Equal(0L, Value(db, "SELECT count(*) FROM inbox_message"), "peer author cannot establish an incoming quote");
            Equal(21L, Value(db, "SELECT at FROM engagement WHERE key='2/43' AND liked=0 AND requested_at=20"),
                "skipped negative preserves original observation time");
            Equal(1L, Value(db, "SELECT count(*) FROM engagement WHERE key='2/41'"), "a peer cancellation never forces a new row");
            Equal(20L, Value(db, "SELECT c.requested_at FROM _confirmed c JOIN engagement e ON e.seq=c.value_seq WHERE e.key='2/41' AND c.field='liked'"),
                "local like at 5 re-observed at 20 despite peer unlike at 10");
            Equal(true, XQuery.Snapshots(store, "likes").Any(x => x.PostId == "41"), "a confirmed like supersedes the peer unlike");
            Equal(true, XQuery.Snapshots(store, "following").Any(x => x.User?.UserId == "42"), "a confirmed follow supersedes the peer unfollow");
            Equal(5L, XQuery.Snapshots(store, "metrics").Single().Counts!.Count("like_count"), "post counter reverts to five");
            Equal(5L, XQuery.Snapshots(store, "account").Single().Counts!.Count("followers"), "account counter reverts to five");
            var timeline = XQuery.Read(store, new(TimeZoneInfo.Utc, 0, 100)).Where(x => x.Value.Id is "41" or "42")
                .Select(x => $"{x.Value.Kind}/{x.Value.Id}/{x.At}/{x.Value.After}").Order(StringComparer.Ordinal);
            Equal("bookmark/41/21/10,follow/42/21/10,like/41/21/10", string.Join(",", timeline),
                "confirmed reactions and follows reappear after cancellation");
            return string.Join("|", new[] { "engagement", "follow", "_confirmed", "people_read" }.Select(table =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"SELECT * FROM {table} ORDER BY 1,2";
                using var rows = cmd.ExecuteReader();
                var values = new List<string>();
                while (rows.Read())
                    values.Add(string.Join(",", Enumerable.Range(0, rows.FieldCount).Select(i => rows.GetValue(i))));
                return string.Join(";", values);
            }));
        }

        var local = await Capture(6);
        Equal(local, await Capture(1), "peer arriving between requests cannot change local facts");
        Equal(local, await Capture(0), "peer already present cannot change local facts");
    }

    static JsonNode XObservation(string json)
    {
        var data = JsonNode.Parse(json)!;
        data["viewer"] ??= new JsonObject { ["id"] = data["account"]!.GetValue<string>() };
        return data;
    }

    static async Task XFieldProgress()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect();
        long sequence = 0;
        async Task Send(string kind, string json, long? observed = null)
        {
            var reply = await port.Deliver(++sequence, "x", kind, XObservation(json), observedAt: observed);
            Equal(null, reply["rejected"], $"accepted X {kind}");
        }
        await Send("page", """
            {"account":"8","startedAt":1,"posts":[{"id":"21","liked":true},{"id":"22","liked":true,"bookmarked":true}],
             "users":[{"id":"23","viewerFollows":true}]}
            """);
        await Send("page", """{"account":"8","startedAt":5,"posts":[{"id":"21","liked":false}]}""");
        await Send("page", """
            {"account":"8","startedAt":20,"posts":[{"id":"21","liked":false,"bookmarked":true},{"id":"22","liked":true,"bookmarked":true}],
             "users":[{"id":"23","viewerFollows":true},{"id":"24","viewerFollows":false},{"id":"25","viewerFollows":false}]}
            """, observed: 21);
        using var db = fixture.Database(fixture.XPath);
        Equal(0L, Value(db, "SELECT count(*) FROM engagement WHERE key='8/21' AND requested_at=20 AND liked IS NOT NULL"),
            "a changed bookmark leaves the unchanged like sparse");
        for (var i = 0; i < 2; i++)
        {
            await Send("list_read", """{"account":"8","startedAt":10,"list":"likes","firstPage":true,"posts":[],"postIds":["21"]}""");
            await Send("action", """{"account":"8","startedAt":10,"action":"unlike","postId":"22"}""", observed: 40);
            await Send("action", """{"account":"8","startedAt":10,"action":"unbookmark","postId":"22"}""");
            await Send("action", """{"account":"8","startedAt":10,"action":"unfollow","user":{"id":"23"}}""");
            await Send("people", """{"account":"8","startedAt":10,"list":"following","firstPage":true,"users":[{"id":"24"}]}""");
        }
        Equal(1L, Value(db, """
            SELECT count(*) FROM engagement e JOIN _confirmed c ON e.seq=c.value_seq
            WHERE e.key='8/21' AND e.liked=0 AND e.requested_at=5 AND c.field='liked' AND c.requested_at=20
            """), "a bookmark update cannot hide a newer unlike from a stale list");
        Equal("bookmarked,liked", Value(db, """
            SELECT group_concat(c.field,',' ORDER BY c.field) FROM engagement e JOIN _confirmed c ON e.seq=c.value_seq
            WHERE e.key='8/22' AND e.liked=1 AND e.bookmarked=1 AND c.requested_at=20 AND c.observed_at=21
            """), "late cancellations preserve each newer positive and its original observation");
        Equal(0L, Value(db, "SELECT count(*) FROM engagement WHERE key='8/22' AND requested_at>1"), "no duplicate confirmations");
        Equal(20L, Value(db, "SELECT c.requested_at FROM follow f JOIN _confirmed c ON f.seq=c.value_seq WHERE f.key='8/23' AND present=1"),
            "stationary follow survives stale unfollow");
        Equal(21L, Value(db, "SELECT at FROM follow WHERE key='8/24' AND present=0 AND requested_at=20"),
            "late stranger list restores the skipped observation");
        Equal(0L, Value(db, "SELECT count(*) FROM follow WHERE key='8/25'"), "unlisted strangers stay out of storage");

        await Send("page", """{"account":"8","startedAt":1,"posts":[{"id":"26","liked":true},{"id":"27","liked":true}]}""");
        await Send("page", """{"account":"8","startedAt":5,"posts":[{"id":"27","liked":false}]}""");
        await Send("page", """{"account":"8","startedAt":20,"posts":[{"id":"26","liked":false},{"id":"27","liked":false}],"users":[{"id":"28","followsViewer":false}]}""");
        for (var i = 0; i < 2; i++)
        {
            await Send("list_read", """{"account":"8","startedAt":10,"list":"likes","firstPage":true,"posts":[],"postIds":["26","27"]}""");
            await Send("people", """{"account":"8","startedAt":10,"list":"followers","firstPage":true,"users":[{"id":"28"}]}""");
        }
        Equal(1L, Value(db, "SELECT count(*) FROM engagement WHERE key='8/26' AND liked=0 AND requested_at=20"),
            "a changed like keeps its request time");
        Equal(1L, Value(db, """
            SELECT count(*) FROM engagement e JOIN _confirmed c ON e.seq=c.value_seq
            WHERE e.key='8/27' AND liked=0 AND c.requested_at=20 AND c.observed_at>20
            """), "an unchanged like advances its confirmation time");
        Equal(2L, Value(db, "SELECT count(*) FROM engagement WHERE key IN ('8/26','8/27') AND liked=0"), "no repeated confirmations");
        Equal(1L, Value(db, "SELECT count(*) FROM follow WHERE key='28/8' AND present=0 AND requested_at=20"),
            "a late incoming list restores the original request time");
        Equal(0L, Value(db, "SELECT count(*) FROM _progress WHERE scope LIKE 'request:%'"), "no request cursors for carried fields");
    }

    static async Task XResponseOrder()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect();
        long sequence = 0;
        async Task Send(string kind, string json)
        {
            var reply = await port.Deliver(++sequence, "x", kind, XObservation(json));
            Equal(null, reply["rejected"], $"accepted X {kind}");
        }

        await Send("page", """{"account":"1","startedAt":800,"posts":[{"id":"2","liked":true}]}""");
        await Send("page", """{"account":"1","startedAt":1002,"posts":[{"id":"2","liked":true}]}""");
        await Send("page", """{"account":"1","startedAt":1001,"posts":[{"id":"2","liked":false,"bookmarked":true}]}""");
        await Send("action", """{"account":"1","startedAt":1002,"action":"unbookmark","postId":"2"}""");
        await Send("action", """{"account":"1","startedAt":1001,"action":"bookmark","postId":"2"}""");
        await Send("folders", """{"account":"1","startedAt":1005,"folders":[{"id":"3","name":"now"}]}""");
        await Send("folders", """{"account":"1","startedAt":1004,"folders":[{"id":"3","name":"old"}]}""");
        await Send("action", """{"account":"1","startedAt":1007,"action":"folder_remove","postId":"2","folderId":"3"}""");
        await Send("list_read", """{"account":"1","startedAt":1006,"list":"folder","firstPage":true,"folderId":"3","posts":[],"postIds":["2"]}""");
        using var db = fixture.Database(fixture.XPath);
        Equal("1", Value(db, "SELECT group_concat(liked,',' ORDER BY seq) FROM engagement"), "unchanged newer response protects liked");
        Equal("1,0", Value(db, "SELECT group_concat(bookmarked,',' ORDER BY seq) FROM engagement"), "actions respect request order independently per flag");
        Equal(3L, Value(db, "SELECT count(*) FROM engagement"), "advancing request time alone writes no patch");
        Equal("800,1001,1002", Value(db, "SELECT group_concat(requested_at,',' ORDER BY seq) FROM engagement"),
            "only changed engagement flags record request time");
        Equal(1006L, Value(db, "SELECT requested_at FROM list_read"), "list records request time");
        await Send("folders", """{"account":"1","startedAt":1010,"folders":[{"id":"3","name":"now"}]}""");
        await Send("action", """{"account":"1","startedAt":1009,"action":"folder_delete","folderId":"3"}""");
        Equal(1L, Value(db, "SELECT count(*) FROM folder"), "stale delete blocked by stationary confirmation");
        await Send("action", """{"account":"1","startedAt":1011,"action":"folder_delete","folderId":"3"}""");
        await Send("folders", """{"account":"1","startedAt":1010,"folders":[{"id":"3","name":"stale"}]}""");
        Equal("gone", Value(db, "SELECT op FROM folder ORDER BY seq DESC LIMIT 1"), "deletion blocks late folder snapshots");
        Equal("now", Value(db, "SELECT group_concat(name) FROM folder"), "reversed folder responses");
        Equal("0", Value(db, "SELECT group_concat(present) FROM folder_item"), "an older list cannot restore membership");

        await Send("page", """{"account":"1","startedAt":1100,"posts":[{"id":"40","liked":false}]}""");
        await Send("page", """{"account":"1","startedAt":1099,"posts":[{"id":"40","liked":true,"bookmarked":false}]}""");
        Equal(0L, Value(db, "SELECT count(*) FROM engagement WHERE key='1/40'"), "a stale positive cannot persist an unrelated negative");
        await Send("list_read", """{"account":"1","startedAt":1101,"list":"likes","firstPage":true,"posts":[],"postIds":["41"]}""");
        await Send("list_read", """
            {"account":"1","startedAt":1102,"list":"likes","firstPage":true,"postIds":["41"],
             "posts":[{"id":"41","liked":false,"bookmarked":true,"content":{"text":"Saved","textComplete":true}}]}
            """);
        Equal("1", Value(db, "SELECT group_concat(liked) FROM engagement WHERE key='1/41'"), "list membership overrides a stale negative flag without a toggle");
        Equal(1L, Value(db, "SELECT count(*) FROM engagement WHERE key='1/41' AND bookmarked=1"), "list preserves independent flags");
        Equal("Saved", Value(db, "SELECT text FROM tweet WHERE key='41'"), "list membership supplies the relationship");
        await Send("page", """{"account":"1","startedAt":1103,"posts":[{"id":"41","liked":false}]}""");
        Equal("1,0", Value(db, "SELECT group_concat(liked,',' ORDER BY seq) FROM engagement WHERE key='1/41'"), "a local list establishes a known relation");

        // Stationary observations stay on the original state rows, even when a stale event arrives.
        await Send("page", """
            {"account":"7","startedAt":1,"posts":[{"id":"11","liked":true},{"id":"12","bookmarked":true}],
             "users":[{"id":"13","viewerFollows":true},{"id":"14","followsViewer":true},{"id":"15","viewerFollows":true}]}
            """);
        const string negatives = """
            {"account":"7","startedAt":5,"posts":[{"id":"11","liked":false},{"id":"12","bookmarked":false}],
             "users":[{"id":"13","viewerFollows":false},{"id":"14","followsViewer":false},{"id":"15","viewerFollows":false}]}
            """;
        await Send("page", negatives);
        await Send("page", negatives.Replace(":5,", ":20,"));
        Equal(0L, Value(db, "SELECT count(*) FROM engagement WHERE requested_at=20"), "stationary engagement");
        Equal(0L, Value(db, "SELECT count(*) FROM follow WHERE requested_at=20"), "stationary follows");
        await Send("list_read", """{"account":"7","startedAt":10,"list":"likes","firstPage":true,"posts":[],"postIds":["11"]}""");
        await Send("action", """{"account":"7","startedAt":10,"action":"bookmark","postId":"12"}""");
        await Send("people", """{"account":"7","startedAt":10,"list":"following","firstPage":true,"users":[{"id":"13"}]}""");
        await Send("people", """{"account":"7","startedAt":10,"list":"verified_followers","firstPage":true,"users":[{"id":"14"}]}""");
        await Send("action", """{"account":"7","startedAt":10,"action":"follow","user":{"id":"15"}}""");
        await Send("action", """{"account":"7","startedAt":11,"action":"like","postId":"11"}""");
        Equal("7/11,7/12", Value(db, """
            SELECT group_concat(key,',' ORDER BY seq) FROM engagement e JOIN _confirmed c ON e.seq=c.value_seq
            WHERE c.requested_at=20 AND coalesce(liked,bookmarked)=0
            """), "late positive records preserve each negative");
        Equal("7/13,14/7,7/15", Value(db, """
            SELECT group_concat(key,',' ORDER BY seq) FROM follow f JOIN _confirmed c ON f.seq=c.value_seq
            WHERE c.requested_at=20 AND present=0
            """), "late people lists and actions preserve both directions");

        await Send("page", """{"account":"7","startedAt":1,"posts":[{"id":"18","liked":true,"bookmarked":true}]}""");
        await Send("page", """{"account":"7","startedAt":5,"posts":[{"id":"18","liked":false,"bookmarked":false}]}""");
        await Send("page", """{"account":"7","startedAt":20,"posts":[{"id":"18","liked":false,"bookmarked":false}]}""");
        foreach (var list in new[] { "likes", "bookmarks" })
            await Send("list_read", $$"""{"account":"7","startedAt":10,"list":"{{list}}","firstPage":true,"posts":[],"postIds":["18"]}""");
        Equal(2L, Value(db, """
            SELECT count(*) FROM engagement e JOIN _confirmed c ON e.seq=c.value_seq
            WHERE key='7/18' AND liked=0 AND bookmarked=0 AND c.requested_at=20
            """),
            "neither stale list revives the other flag on the same post");

        var page = JsonNode.Parse("""
            {"account":"7","viewer":{"id":"7"},"startedAt":10,"posts":[{"id":"16","liked":true}],"users":[{"id":"17","viewerFollows":true}]}
            """)!.AsObject();
        foreach (var field in new[] { "startedAt", "viewer" })
        {
            var invalid = page.DeepClone().AsObject();
            invalid.Remove(field);
            var reply = await port.Deliver(++sequence, "x", "page", invalid);
            Equal(true, reply["rejected"]?.GetValue<bool>(), $"missing X {field}");
        }
        page["viewer"]!["id"] = "8";
        var mismatch = await port.Deliver(++sequence, "x", "page", page);
        Equal(true, mismatch["rejected"]?.GetValue<bool>(), "viewer must match the account");
        Equal(0L, Value(db, "SELECT count(*) FROM engagement WHERE key='7/16'"), "invalid pages leave no engagement");
        Equal(0L, Value(db, "SELECT count(*) FROM follow WHERE key='7/17'"), "invalid pages leave no follow");
    }

    static async Task XAudience()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect();
        long sequence = 0;
        async Task Send(string kind, string json)
        {
            var reply = await port.Deliver(++sequence, "x", kind, XObservation(json));
            Equal(null, reply["rejected"], $"accepted X {kind}");
        }

        const string page = """
            {"account":"1","viewer":{"id":"1","followers":4,"posts":5},"startedAt":800,"posts":[
             {"id":"7","content":{"author":{"id":"1"},"text":"mine","textComplete":true,"articleText":"body",
               "inReplyToUserId":"9","mentions":[{"id":"9","handle":"u"}],"metrics":{"likes":4,"views":0},
               "urls":["http://example.org/"],"media":[{"url":"https://example.org/img","durationMs":4,
                 "variants":[{"url":"https://example.org/vid","bitrate":500}]}]}}]}
            """;
        await Send("page", page);
        await Send("page", page);
        const string people = """
            {"account":"1","startedAt":900,"list":"likers","postId":"7","firstPage":true,
             "users":[{"id":"2","avatarUrl":"https://example.org/u","bio":"a","followsViewer":true}]}
            """;
        await Send("people", people);
        await Send("people", people);
        await Send("people", people.Replace("likers", "retweeters"));
        await Send("people", people.Replace("\"1\"", "\"3\""));
        await Send("page", """{"account":"1","startedAt":900,"quoteId":"7","posts":[{"id":"70","content":{"author":{"id":"2"},"text":"quote","textComplete":true,"quotedId":"7"}}]}""");
        await Send("page", """{"account":"3","startedAt":900,"quoteId":"7","posts":[{"id":"70","content":{"author":{"id":"2"},"text":"quote","textComplete":true,"quotedId":"7"}}]}""");
        await Send("people", """{"account":"1","list":"following","firstPage":true,"users":[{"id":"2"}],"startedAt":901}""");
        await Send("action", """{"account":"1","action":"unfollow","user":{"id":"2"},"startedAt":905}""");
        await Send("people", """{"account":"1","list":"following","firstPage":true,"users":[{"id":"2"}],"startedAt":903}""");
        await Send("page", """
            {"account":"1","startedAt":910,"posts":[],"users":[{"id":"3","viewerFollows":false,"followsViewer":false},
                {"id":"4","viewerFollows":true}]}
            """);
        await Send("page", """{"account":"1","startedAt":920,"posts":[],"users":[{"id":"4","viewerFollows":true}]}""");
        await Send("page", """{"account":"1","startedAt":915,"posts":[],"users":[{"id":"4","viewerFollows":false}]}""");
        await Send("page", """{"account":"1","startedAt":930,"posts":[],"users":[{"id":"4","viewerFollows":false}]}""");
        await Send("action", """{"account":"1","action":"unfollow","user":{"id":"5"},"startedAt":940}""");
        // A newer negative observation on an unknown user must still reject an older late positive response.
        await Send("page", """{"account":"1","startedAt":960,"posts":[],"users":[{"id":"6","viewerFollows":false}]}""");
        await Send("page", """{"account":"1","startedAt":950,"posts":[],"users":[{"id":"6","viewerFollows":true}]}""");
        await Send("page", page.Replace("800", "810").Replace("\"likes\":4", "\"likes\":5"));
        await Send("page", page);
        using var db = fixture.Database(fixture.XPath);
        Equal("1/7/like/2,1/7/repost/2", Value(db, "SELECT group_concat(key,',' ORDER BY seq) FROM post_reaction"), "post audience scope and dedup");
        Equal("1/70=quote", Value(db, "SELECT group_concat(key||'='||kind) FROM inbox_message"), "verify quote ID against owner");
        Equal("1,0", Value(db, "SELECT group_concat(present,',' ORDER BY seq) FROM follow WHERE key='1/2'"), "follow and stale list");
        Equal(1L, Value(db, "SELECT count(*) FROM follow WHERE key='2/1' AND present=1"), "incoming follow");
        Equal(0L, Value(db, "SELECT count(*) FROM follow WHERE key IN ('1/3','3/1')"), "no negative rows for strangers");
        Equal("1:910,0:930", Value(db, "SELECT group_concat(present||':'||requested_at,',' ORDER BY seq) FROM follow WHERE key='1/4'"),
            "unchanged flags advance request order without writing rows");
        Equal(1L, Value(db, "SELECT count(*) FROM follow WHERE key='1/5' AND present=0 AND requested_at=940"),
            "explicit unfollow without prior state");
        Equal(0L, Value(db, "SELECT count(*) FROM follow WHERE key='1/6'"),
            "initial negative observation blocks older late positive response without persisting stranger");
        Equal("4,5", Value(db, "SELECT group_concat(like_count,',' ORDER BY seq) FROM post_metrics"), "no stationary or late metric patches");
        Equal(2L, Value(db, "SELECT count(*) FROM post_metrics"), "repeated authors do not produce patches");
        Equal("1", Value(db, "SELECT group_concat(account) FROM post_metrics"), "post metrics record the author once");
        Equal(1L, Value(db, "SELECT count(*) FROM post_metrics WHERE impression_count=0 AND reply_count IS NULL"), "zero and missing counts");
        Equal(1L, Value(db, "SELECT count(*) FROM account_metrics WHERE followers=4 AND posts=5"), "owner counters");
        Equal("account,followers,impression_count,posts", Value(db, """
            SELECT group_concat(field,',' ORDER BY field) FROM _confirmed WHERE requested_at=810
            """), "stationary profile and post metrics confirm independently of changed counters");
        Equal(1L, Value(db, "SELECT count(*) FROM tweet WHERE in_reply_to_user_id='9' AND article_text='body' AND json_extract(media_json,'$[0].variants[0].bitrate')=500"), "rich content");
        Equal(1L, Value(db, "SELECT count(*) FROM user WHERE avatar_url='https://example.org/u' AND bio='a'"), "profile");
        await Send("page", """
            {"account":"1","startedAt":980,"posts":[],"users":[{"id":"8","handle":"new","name":"New","bio":"","followers":2}]}
            """);
        await Send("page", """
            {"account":"1","startedAt":970,"posts":[],"users":[{"id":"8","handle":"old","name":"Old","bio":"old","followers":9,"avatarUrl":"https://example.org/8"}]}
            """);
        Equal(1L, Value(db, "SELECT count(*) FROM user WHERE key='8' AND requested_at=980 AND handle='new' AND name='New' AND bio='' AND followers=2"),
            "profile fields share the response request time");
        Equal(1L, Value(db, """
            SELECT count(*) FROM user WHERE key='8' AND requested_at=970 AND avatar_url='https://example.org/8'
                AND handle IS NULL AND name IS NULL AND bio IS NULL AND followers IS NULL
            """), "a late profile fills only previously absent fields");
        var unchanged = page.Replace("\"likes\":4", "\"likes\":5");
        var corrected = unchanged.Replace("\"1\"", "\"3\"");
        await Send("page", corrected.Replace("800", "820"));
        await Send("page", corrected.Replace("800", "840"));
        await Send("page", unchanged.Replace("800", "830"));
        Equal("1,3", Value(db, "SELECT group_concat(account,',' ORDER BY seq) FROM post_metrics"),
            "unchanged counts accept an author correction and reject a stale author after reconfirmation");
    }

    static async Task XTextRollover()
    {
        using var fixture = new Fixture();
        // Imported posts have an author but no browser progress marker.
        using (var archive = new SegmentStreamWriter(fixture.Store, XSchema.Schema, "archive"))
            archive.Run(r =>
            {
                r.WriteState("tweet", "700", "set", 999, "export", new Dictionary<string, object?> {
                    ["post_id"] = "700", ["author_id"] = "17", ["text"] = "my earlier post" });
                r.WriteState("post_metrics", "701", "set", 999, "export", new Dictionary<string, object?> {
                    ["post_id"] = "701", ["like_count"] = 4L });
                return 0;
            });
        await using (var first = await fixture.Connect())
        {
            await first.Deliver(1, "x", "page", JsonNode.Parse("""
                {"account":"17","viewer":{"id":"17"},"startedAt":1010,"posts":[{"id":"8","liked":true,"content":{"text":"complete","textComplete":true}},
                 {"id":"701","content":{"author":{"id":"17"},"text":"mine","textComplete":true,"metrics":{"likes":4}}}]}
                """)!);
            await first.Deliver(2, "x", "people", JsonNode.Parse("""
                {"account":"17","viewer":{"id":"17"},"startedAt":1011,"postId":"700","list":"likers","firstPage":true,"users":[{"id":"18"}]}
                """)!);
        }
        var future = DateTimeOffset.UtcNow.AddMonths(1).ToUnixTimeMilliseconds();
        using (var rotate = new SegmentStreamWriter(fixture.Store, XSchema.Schema, "fixture", clockUtcMs: () => future))
            rotate.Stop();
        await using (var next = await fixture.Connect())
        {
            await next.Deliver(3, "x", "page", JsonNode.Parse("""
                {"account":"17","viewer":{"id":"17"},"startedAt":1012,"posts":[{"id":"8","liked":true,"content":{"text":"com…","textComplete":false,"lang":"en"}}]}
                """)!);
            await next.Deliver(4, "x", "people", JsonNode.Parse("""
                {"account":"17","viewer":{"id":"17"},"startedAt":1013,"postId":"700","list":"likers","firstPage":true,"users":[{"id":"19"}]}
                """)!);
        }
        var store = new Store(fixture.Store);
        var liveStream = store.ReadSegmentStreamId("facts", "x")!;
        var paths = store.LatestSegments("facts", "x", liveStream).Select(s => s.Path).ToArray();
        Equal(true, paths.Length >= 2, "closed X segment");
        using (var db = fixture.Database(paths[0]))
            Equal(1L, Value(db, "SELECT count(*) FROM post_metrics WHERE key='701' AND account='17' AND like_count IS NULL"),
                "an unchanged counter can gain its missing author");
        Equal(false, SegmentFolder.FoldLatest([paths[^1]], "tweet").ContainsKey("701"), "post body is not carried");
        var metrics = SegmentFolder.FoldLatest([paths[^1]], "post_metrics")["701"];
        Equal("17", metrics.Values["account"], "the author survives rollover without the tweet");
        Equal(4L, metrics.Values["like_count"], "the carried count keeps its original value");
        Equal(true, SegmentFolder.FoldLatest(paths, "post_reaction").ContainsKey("17/700/like/18"), "list opened in import segment");
        Equal(true, SegmentFolder.FoldLatest(paths, "post_reaction").ContainsKey("17/700/like/19"), "list opened directly for an archived post");
        var tweet = SegmentFolder.FoldLatest(paths, "tweet")["8"];
        Equal("complete", tweet.Values["text"], "a new segment cannot replace complete text with a preview");
        Equal("en", tweet.Values["lang"], "other fields are still observed across segments");
    }

    static async Task XArticleBackfill()
    {
        using var fixture = new Fixture();
        using (var archive = new SegmentStreamWriter(fixture.Store, XSchema.Schema, "archive"))
            archive.Run(r =>
            {
                r.WriteState("tweet", "21", "set", 900, "export", new Dictionary<string, object?> {
                    ["post_id"] = "21", ["article_text"] = "imported body" });
                return 0;
            });
        var future = DateTimeOffset.UtcNow.AddMonths(1).ToUnixTimeMilliseconds();
        using (var rotate = new SegmentStreamWriter(fixture.Store, XSchema.Schema, "fixture", clockUtcMs: () => future))
            rotate.Stop();
        await using var port = await fixture.Connect();
        await port.Deliver(1, "x", "page", JsonNode.Parse("""
            {"account":"17","viewer":{"id":"17"},"startedAt":1000,"posts":[
              {"id":"20","bookmarked":true,"content":{"text":"link","textComplete":true,"articleTitle":"missing"}},
              {"id":"21","liked":true,"content":{"text":"link","textComplete":true,"articleTitle":"imported"}},
              {"id":"22","liked":true,"content":{"text":"note","textComplete":true}},
              {"id":"23","content":{"author":{"id":"17"},"text":"mine","textComplete":true,"quotedId":"24"}},
              {"id":"24","content":{"text":"link","textComplete":true,"articleTitle":"quoted"}}]}
            """)!);
        async Task<string> Poll(string account) => string.Join(",", (await port.Exchange(new JsonObject {
            ["type"] = "x_articles", ["account"] = account }))["articles"]!.AsArray().Select(v => v!.GetValue<string>()));
        Equal("", await Poll("18"), "do not open another account's articles");
        Equal("24,20", await Poll("17"), "only missing bodies, including direct references and excluding earlier imports");
        await port.Deliver(2, "x", "page", JsonNode.Parse("""
            {"account":"17","viewer":{"id":"17"},"startedAt":1001,"posts":[{"id":"20","bookmarked":true,"content":{"text":"link","textComplete":true,"articleText":"body"}}]}
            """)!);
        Equal("24", await Poll("17"), "completed articles drop out on the next poll");
        await port.Deliver(3, "x", "page", JsonNode.Parse("""
            {"account":"18","viewer":{"id":"18"},"startedAt":1002,"posts":[{"id":"24","articleText":"wrong account"}]}
            """)!);
        Equal("24", await Poll("17"), "a different account cannot backfill the quoted article");
        await port.Deliver(4, "x", "page", JsonNode.Parse("""
            {"account":"17","viewer":{"id":"17"},"startedAt":1003,"posts":[{"id":"24","articleText":"quoted body"}]}
            """)!);
        Equal("", await Poll("17"), "a standalone detail page can complete a direct reference");
        var store = new Store(fixture.Store);
        var paths = store.LatestSegments("facts", "x", store.FactStreams("x").Single()).Select(s => s.Path).ToArray();
        Equal("quoted body", SegmentFolder.FoldLatest(paths, "tweet")["24"].Values["article_text"],
            "preserve a body even when the detail response has no engagement");
    }

    static async Task XLists()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect();
        long sequence = 0;
        async Task Send(string kind, string json)
        {
            var reply = await port.Deliver(++sequence, "x", kind, JsonNode.Parse(json)!);
            Equal(null, reply["rejected"], $"accepted X {kind}");
        }

        await Send("folders", """{"account":"17","viewer":{"id":"17"},"startedAt":1000,"folders":[{"id":"7","name":"Read"}]}""");
        await Send("action", """{"account":"17","viewer":{"id":"17"},"startedAt":1001,"action":"folder_rename","folderId":"7","name":"Later"}""");
        var list = JsonNode.Parse("""
            {"account":"17","viewer":{"id":"17"},"startedAt":1003,"list":"folder","folderId":"7","firstPage":true,
             "posts":[{"id":"9","inFolder":true,"content":{"text":"Saved","textComplete":true}}],"postIds":["9","3"],
             "syncId":"22222222-2222-2222-2222-222222222222"}
            """)!;
        foreach (var field in new[] { "posts", "postIds" })
        {
            var invalid = list.DeepClone();
            invalid["viewer"]!["handle"] = "rejected";
            invalid[field]![0] = "invalid";
            var reply = await port.Deliver(++sequence, "x", "list_read", invalid);
            Equal(true, reply["rejected"]?.GetValue<bool>(), $"invalid {field} rejects the entire list");
        }
        ++sequence;
        for (var i = 0; i < 2; i++)
        {
            var reply = await port.Deliver(sequence, "x", "list_read", list, observedAt: 1004);
            Equal(null, reply["rejected"], "accepted X list with posts");
        }
        await Send("list_read", """{"account":"17","viewer":{"id":"17"},"startedAt":1004,"list":"folder","folderId":"7","firstPage":false,"posts":[],"postIds":[]}""");
        await Send("sync", """
            {"syncId":"22222222-2222-2222-2222-222222222222","trigger":"alarm","startedAt":1001,"endedAt":1005,"result":"anchor_missing"}
            """);
        await Send("action", """{"account":"17","viewer":{"id":"17"},"startedAt":1006,"action":"folder_remove","folderId":"7","postId":"3"}""");
        await Send("action", """{"account":"17","viewer":{"id":"17"},"startedAt":1007,"action":"folder_delete","folderId":"7"}""");
        using var db = fixture.Database(fixture.XPath);
        Equal("Read,Later", Value(db, "SELECT group_concat(name,',' ORDER BY seq) FROM folder"), "folder names retain changes");
        Equal("gone", Value(db, "SELECT op FROM folder WHERE key='17/7' ORDER BY seq DESC LIMIT 1"), "folder deletion is explicit");
        Equal(0L, Value(db, "SELECT count(*) FROM user WHERE handle='rejected'"), "invalid list leaves no viewer patch");
        Equal(1L, Value(db, """
            SELECT count(*) FROM tweet t JOIN folder_item f USING(obs) JOIN list_read l ON l.at=t.at AND l.run=t.run
            WHERE t.key='9' AND f.key='17/7/9' AND f.at=t.at AND t.at=1004 AND f.requested_at=l.requested_at AND l.requested_at=1003
            """), "list, membership and tweet share a delivery");
        Equal("Saved", Value(db, "SELECT text FROM tweet WHERE key='9'"), "folder membership alone makes a post relevant");
        Equal(2L, Value(db, "SELECT count(*) FROM list_read"), "empty pages also produce list observations");
        Equal("""["9","3"]""", Value(db, "SELECT post_ids FROM list_read WHERE first_page=1"), "list order is preserved");
        Equal("anchor_missing", Value(db, """
            SELECT result FROM sync JOIN list_read USING(sync_id)
            WHERE sync.trigger='alarm' AND sync.started_at=1001 AND sync.ended_at=1005 AND sync.via='web'
            """), "list observations join their refresh by sync_id");
        Equal("1,0", Value(db, "SELECT group_concat(present,',' ORDER BY seq) FROM folder_item WHERE key='17/7/3'"),
            "explicit removal clears membership");
        Equal("1", Value(db, "SELECT group_concat(present,',' ORDER BY seq) FROM folder_item WHERE key='17/7/9'"),
            "empty pages do not remove members");
        Console.WriteLine("PASS: X folders, explicit membership, ordered list reads and background refresh identity");
    }

    static async Task XDiagnostics()
    {
        using var fixture = new Fixture();
        var mismatch = JsonNode.Parse("""{"evidence":"schema_broken","reason":"schema_mismatch","operation":"Likes","field":"favorited"}""")!;
        var invalid = JsonNode.Parse("""
            {"account":"17","viewer":{"id":"17"},"startedAt":1000,"posts":[{"id":"89","liked":true},
                {"id":"90","liked":true,"content":{"text":"private","textComplete":true}}]}
            """)!;
        var content = invalid["posts"]![1]!["content"]!;
        content["text"] = "private" + new string('界', 35_000);
        await using (var port = await fixture.Connect())
        {
            await port.Deliver(1, "x", "diagnostic", mismatch);
            var bad = await port.Deliver(2, "x", "page", invalid);
            Equal(true, bad["rejected"]?.GetValue<bool>(), "oversized UTF-8 text rejects the whole batch");
        }
        await using (var port = await fixture.Connect())
        {
            var replay = await port.Deliver(2, "x", "page", invalid);
            Equal(true, replay["rejected"]?.GetValue<bool>(), "rejection survives a lost acknowledgement");
            content["text"] = "private";
            content["card"] = new JsonObject { ["title"] = new string('x', 64 * 1024) };
            var large = await port.Deliver(3, "x", "page", invalid);
            Equal(true, large["rejected"]?.GetValue<bool>(), "JSON size includes the object structure");
            content["card"] = new JsonObject { ["url"] = "http://example.test/private" };
            var insecure = await port.Deliver(4, "x", "page", invalid);
            Equal(true, insecure["rejected"]?.GetValue<bool>(), "card URLs must be HTTPS");
            var handle = await port.Deliver(5, "x", "page", JsonNode.Parse("""{"account":"@viewer","viewer":{"id":"17"},"startedAt":1000,"posts":[{"id":"8","liked":true}]}""")!);
            Equal(true, handle["rejected"]?.GetValue<bool>(), "handles cannot identify an account");
            await port.Deliver(6, "x", "diagnostic", mismatch);
            await port.Deliver(7, "x", "diagnostic", JsonNode.Parse("""{"evidence":"schema_broken","reason":"schema_mismatch","operation":"Bookmarks","field":"instructions"}""")!);
        }
        var schema = JsonNode.Parse("""
            {"schema":{"operation":"NewOp","variants":[
              {"path":"operation","value":"NewOp","shape":{"data":{},"errors":[]}},
              {"path":"__typename","value":"NewResult","shape":{"body":"private","entities":{"users":{"782374":{}}}}}]}}
            """)!;
        var failed = JsonNode.Parse("""
            {"evidence":"action_failed","operation":"FavoriteTweet","codes":[145,200],"message":"private"}
            """)!;
        var http = JsonNode.Parse("""{"evidence":"http_error","operation":"Likes","field":"status_429"}""")!;
        await using (var next = await fixture.Connect(sessionId: Guid.NewGuid()))
        {
            await next.Deliver(8, "x", "diagnostic", mismatch);
            await next.Deliver(9, "x", "schema", schema);
            await next.Deliver(10, "x", "diagnostic", failed);
            await next.Deliver(11, "x", "diagnostic", http);
            await next.Deliver(12, "x", "page", JsonNode.Parse("""
                {"account":"17","viewer":{"id":"17"},"startedAt":1010,"posts":[],"schema":{"operation":"UserRepliesV3","variants":[
                  {"path":"operation","value":"UserRepliesV3","shape":{"data":{}}},
                  {"path":"__typename","value":"Tweet","shape":{"__typename":"","legacy":{},"extra":false}}]}}
                """)!);
            await next.Deliver(13, "x", "diagnostic", JsonNode.Parse("""
                {"evidence":"schema_broken","reason":"hook","operation":"UserRepliesV3"}
                """)!);
        }
        await using (var next = await fixture.Connect(sessionId: Guid.NewGuid()))
        {
            await next.Deliver(14, "x", "schema", schema);
            await next.Deliver(15, "x", "diagnostic", failed);
            await next.Deliver(16, "x", "diagnostic", http);
            await next.Deliver(17, "x", "diagnostic", failed);
            await next.Deliver(18, "x", "diagnostic", JsonNode.Parse("""
                {"evidence":"sync_failed","operation":"Likes","field":"seen_Me_A"}
                """)!);
            await next.Deliver(19, "x", "diagnostic", JsonNode.Parse("""
                {"evidence":"sync_failed","operation":"Likes","field":"seen_A_Me"}
                """)!);
        }
        using var db = fixture.Database(fixture.XPath);
        Equal(0L, Value(db, "SELECT count(*) FROM engagement"), "no partial facts from a rejected batch");
        Equal(0L, Value(db, "SELECT count(*) FROM tweet"), "rejected content is not stored");
        Equal(1L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='sync_failed'"), "request order does not affect session dedup");
        Equal(1L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='delivery_rejected'"),
            "one rejection per page operation in a session");
        Equal(1L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='delivery_rejected' AND detail LIKE '%page%text%'"),
            "rejection detail identifies only the delivery kind and failed field");
        Equal(0L, Value(db, "SELECT count(*) FROM _coverage WHERE detail LIKE '%private%'"), "coverage never contains rejected content");
        Equal(2L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='http_error' AND detail LIKE '%status_429%'"),
            "run problems are recorded once per Chrome session");
        Equal(0L, Value(db, "SELECT count(*) FROM _coverage WHERE detail LIKE '%782374%'"), "no dynamic user keys");
        Equal(2L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='unknown_variant'"), "only undeclared variants");
        Equal(3L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='schema_broken'"), "two mismatches and hook");
        Equal(1L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='unknown_field'"), "only undeclared tweet key");
        Equal(6L, Value(db, "SELECT count(*) FROM _coverage WHERE mode='drift' AND scope='x' AND start_at=end_at"),
            "all drift uses observation time");
        Equal(1L, Value(db, """
            SELECT count(*) FROM _coverage WHERE mode='drift' AND json_extract(detail,'$.fp')='x:broken:hook'
            """), "hook errors use a single fingerprint");
        Equal("NewOp", Value(db, """
            SELECT json_extract(detail,'$.at') FROM _coverage WHERE mode='drift' AND json_extract(detail,'$.fp')='x:variant:operation=NewOp'
            """), "locate the unrecognized operation");
        Equal("str", Value(db, """
            SELECT json_extract(detail,'$.shape.body') FROM _coverage WHERE mode='drift' AND json_extract(detail,'$.fp')='x:variant:__typename=NewResult'
            """), "retain field types only");
        Equal(2L, Value(db, """
            SELECT count(*) FROM _coverage WHERE mode='web' AND evidence='action_failed' AND detail='FavoriteTweet codes=145,200'
            """), "action errors retain numeric codes once per session");
        using var browser = fixture.Database();
        Equal(0L, Value(browser, "SELECT count(*) FROM rejected_delivery"), "X payloads do not enter browser facts");
        Console.WriteLine("PASS: X delivery limits, whole-batch rejection, privacy and diagnostics");
    }

    static async Task XOptionalSchema()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect();
        var wide = new JsonObject();
        for (int i = 0; i < 1000; i++) wide[new string('k', 70) + i] = true;
        var oversized = JsonNode.Parse("""{"schema":{"operation":"Feed","variants":[{"path":"__typename","value":"TooWide"}]}}""")!;
        oversized["schema"]!["variants"]![0]!["shape"] = wide;
        var actions = new[] {
            oversized,
            JsonNode.Parse("""{"schema":{"operation":"Feed","variants":false}}""")!,
            JsonNode.Parse("""{"issues":[null]}""")!,
            JsonNode.Parse("""{"schema":{"operation":"81234","variants":[{"path":"operation","value":"81234","shape":{}}]}}""")!,
            JsonNode.Parse("""{"schema":{"operation":"Feed","variants":[{"path":"__typename","value":"81234","shape":{}}]}}""")!,
            JsonNode.Parse("""{"schema":{"operation":"Feed-v2.1","variants":[{"path":"__typename","value":"Result.Item-v2","shape":{"a-b.c":1,"81234":0,"/private":0}}]}}""")!,
        };
        int sequence = 0;
        foreach (var data in actions)
        {
            data["account"] = "17";
            data["viewer"] = new JsonObject { ["id"] = "17" };
            data["startedAt"] = 1000 + sequence;
            data["postId"] = "89";
            data["action"] = "like";
            await port.Deliver(++sequence, "x", "action", data);
        }
        using var db = fixture.Database(fixture.XPath);
        Equal((long)actions.Length, Value(db, "SELECT count(*) FROM action"), "optional schema cannot reject valid actions");
        Equal(0L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='delivery_rejected' OR detail LIKE '%81234%' OR detail LIKE '%private%' OR detail LIKE '%TooWide%'"),
            "invalid names, oversized schema and dynamic keys stay out of coverage");
        Equal(1L, Value(db, """
            SELECT count(*) FROM _coverage WHERE evidence='unknown_variant' AND json_extract(detail,'$.value')='Result.Item-v2'
                AND json_extract(detail,'$.shape."a-b.c"')='num'
            """), "accept dots and hyphens in names");
    }

    static void XUndecodableSchema()
    {
        using var fixture = new Fixture();
        using var receiver = new BrowserDatabase(fixture.Store, fixture.Hello, 1000);
        using var diagnostic = JsonDocument.Parse($$$"""
            {"sequence":1,"observedAtUtcMs":1001,"scope":"x","kind":"diagnostic","browserSession":"{{{fixture.Hello.BrowserSession}}}",
             "data":{"evidence":"schema_broken","operation":"\ud800","reason":"hook"}}
            """);
        receiver.Receive(diagnostic.RootElement, 1001, out _);
        using var delivery = JsonDocument.Parse($$$"""
            {"sequence":2,"observedAtUtcMs":1002,"scope":"x","kind":"action","browserSession":"{{{fixture.Hello.BrowserSession}}}",
             "data":{"account":"17","viewer":{"id":"17"},"startedAt":1001,"action":"like","postId":"89",
              "schema":{"operation":"Feed","variants":[{"path":"__typename","value":"Tweet","shape":{"\ud800":1}}]},
              "issues":[{"evidence":"schema_broken","operation":"\ud800","reason":"hook"}]}}
            """);
        var reply = receiver.Receive(delivery.RootElement, 1002, out _);
        Equal(false, reply.Rejected, "undecodable keys and discriminators cannot reject the action");
        using var db = fixture.Database(fixture.XPath);
        Equal(1L, Value(db, "SELECT count(*) FROM action"), "valid action survives malformed diagnostic encoding");
    }

    static async Task XRejectedSession()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect();
        var rejected = new JsonObject { ["type"] = "delivery", ["scope"] = "x", ["kind"] = "page",
            ["data"] = new JsonObject(), ["observedAtUtcMs"] = 500 };
        int sequence = 0;
        var backlog = Guid.NewGuid();
        foreach (var session in new[] { backlog, fixture.Hello.BrowserSession, Guid.Empty })
        {
            rejected["sequence"] = ++sequence;
            rejected["browserSession"] = session;
            await port.Exchange(rejected);
        }
        using var db = fixture.Database(fixture.XPath);
        Equal(1L, Value(db, $"SELECT count(*) FROM _progress WHERE scope='diagnostic:{fixture.Hello.ProfileId}:{backlog}:delivery_rejected:page'"),
            "rejection is keyed by the original browser session");
        Equal(2L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='delivery_rejected'"),
            "backlogged rejections belong to their delivery session, invalid session uses the connection");
    }

    static void XDriftTransaction()
    {
        using var fixture = new Fixture();
        using var document = JsonDocument.Parse("""
            {"account":"17","viewer":{"id":"17"},"startedAt":499,"posts":[{"id":"89","liked":true}],
             "schema":{"operation":"Feed","variants":[{"path":"operation","value":"Feed","shape":{"data":{}}}]},
             "issues":[{"evidence":"schema_broken","reason":"schema_mismatch","operation":"Feed","field":"rest_id",
                        "shape":{"data":{}}}]}
            """);
        var capture = XDatabase.Prepare("page", document.RootElement);
        var delivery = new BrowserDatabase.Delivery(1, 500, Guid.NewGuid(), "x", "page", document.RootElement);
        foreach (var identity in new[] { "v1", "v1", "v2" })
        {
            using var writer = new SegmentStreamWriter(fixture.Store, XSchema.Schema, identity);
            using var db = fixture.Database(writer.CurrentPath);
            int Apply(SegmentRound round)
            {
                capture(new(round, "chrome", "fixture", delivery, false));
                return 0;
            }
            if ((long)Value(db, "SELECT count(*) FROM _runs")! == 1)
            {
                try { writer.Run<int>(r => { Apply(r); throw new OperationCanceledException(); }); }
                catch (OperationCanceledException) { }
                Equal(0L, Value(db, "SELECT count(*) FROM _coverage"), "rolled back schema signals");
                Equal(0L, Value(db, "SELECT count(*) FROM _progress WHERE scope LIKE 'drift:%'"), "rolled back fingerprints");
                Equal(0L, Value(db, "SELECT count(*) FROM engagement"), "rolled back engagement");
            }
            writer.Run(Apply);
            Equal(1L, Value(db, "SELECT count(*) FROM engagement"), "unchanged facts do not repeat");
            Equal(identity == "v1" ? 2L : 4L, Value(db, "SELECT count(*) FROM _coverage WHERE mode='drift' AND start_at=500"),
                "new identities may report the same operation and parser failure again");
        }
    }

    static async Task History()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect();
        using var db = fixture.Database();
        var next = (await port.Exchange(new JsonObject { ["type"] = "history_poll" }))["history"]!;
        Equal("backfill", next["direction"]!.GetValue<string>(), "receiver chooses the history range");
        var previous = next["cursor"]!.GetValue<long>();
        var range = next.DeepClone();
        range["startTime"] = previous - 600_000;
        range["pages"] = JsonNode.Parse("""
            [{"url":"https://example.test","title":"Chrome history title","visits":[
                {"id":"15","visitId":"155","visitTime":1770000000000.5,"transition":"link","referringVisitId":"0","isLocal":true},
                {"id":"15","visitId":"156","visitTime":1770000001000,"transition":"reload","referringVisitId":"155","isLocal":true}
            ]}]
            """);
        Execute(db, """
            CREATE TRIGGER fail_second_visit BEFORE INSERT ON visit WHEN NEW.visit_id='156'
            BEGIN SELECT RAISE(ABORT,'fixture rejects the second visit'); END;
            """);
        await port.Deliver(1, "history", "range", range, expectedOk: false);
        Equal(0L, Value(db, "SELECT COUNT(*) FROM visit"), "failed range rolls back earlier visits");
        Equal(0L, Value(db, "SELECT COUNT(*) FROM page"), "failed range rolls back its page title");
        Equal(previous, Value(db, "SELECT json_extract(value_json,'$.backfill') FROM _progress WHERE scope LIKE 'history:%'"), "failed visits do not advance the cursor");
        Equal(0L, Value(db, "SELECT COUNT(*) FROM _progress WHERE scope LIKE 'delivery:%'"), "failed range is not acknowledged");
        Equal(1L, Value(db, "SELECT COUNT(*) FROM _coverage WHERE evidence='read_failed' AND scope='history'"), "failed round records one read failure in its scope");
        Equal(null, Value(db, "SELECT stopped_at FROM _runs"), "failed round keeps the run open");

        Execute(db, "DROP TRIGGER fail_second_visit");
        var reply = await port.Deliver(1, "history", "range", range);
        Equal(previous - 600_000, reply["history"]!["cursor"]!.GetValue<long>(), "host asks for the next range after commit");
        Equal(previous - 600_000, Value(db, "SELECT json_extract(value_json,'$.backfill') FROM _progress WHERE scope LIKE 'history:%'"), "cursor commits with successful visits");
        Equal(2L, Value(db, "SELECT COUNT(*) FROM visit"), "retry commits both visits");
        Equal("", Value(db, "SELECT referring_visit_id FROM visit WHERE visit_id='155'"), "Chrome no-referrer sentinel");
        Equal("Chrome history title", Value(db, "SELECT title FROM page"), "history ranges still capture page titles");
        await port.Deliver(1, "history", "range", range);
        Equal(2L, Value(db, "SELECT COUNT(*) FROM visit"), "repeat range does not duplicate visits");
        Equal(1L, Value(db, "SELECT COUNT(*) FROM page"), "repeat range does not duplicate titles");
        Equal(1L, Value(db, "SELECT COUNT(*) FROM _coverage WHERE evidence='range_read'"), "history coverage comes from the committed cursor");
        Console.WriteLine("PASS: history receiver range, retained visits and titles, atomic failure and retry");
    }

    static async Task HistoryRollover()
    {
        using var fixture = new Fixture();
        var origin = DateTimeOffset.UtcNow.AddMinutes(-4).ToUnixTimeMilliseconds();
        // Seed a disconnected profile so that two forward polls are already due.
        using (var seed = new BrowserDatabase(fixture.Store, fixture.Hello, origin)) seed.Stop(origin, null);
        var pages = new JsonArray(new JsonObject
        {
            ["url"] = "https://example.test/history",
            ["title"] = "First",
            ["visits"] = new JsonArray(Visit("old", origin - 120_000), Visit("overlap", origin + 20_000))
        });
        await using (var first = await fixture.Connect())
        {
            var range = (await first.Exchange(new JsonObject { ["type"] = "history_poll" }))["history"]!;
            Equal("forward", range["direction"]!.GetValue<string>(), "forward poll after a disconnect");
            Equal(origin - 60_000, range["startTime"]!.GetValue<long>(), "first poll includes one minute of overlap");
            range["endTime"] = origin + 60_000;
            range["pages"] = pages.DeepClone();
            await first.Deliver(1, "history", "range", range);
        }
        using (var old = fixture.Database())
            Equal("old,overlap", Value(old, "SELECT group_concat(visit_id,',' ORDER BY seq) FROM visit"), "full Chrome page includes the older visit");

        var future = DateTimeOffset.UtcNow.AddMonths(1).ToUnixTimeMilliseconds();
        using (var rotate = new SegmentStreamWriter(fixture.Store, BrowserSchema.Schema, "fixture", clockUtcMs: () => future))
            rotate.Stop();
        Equal(2, fixture.Paths.Length, "month change sealed the segment");
        await using var second = await fixture.Connect();
        var next = (await second.Exchange(new JsonObject { ["type"] = "history_poll" }))["history"]!;
        Equal(origin + 60_000, next["cursor"]!.GetValue<long>(), "next segment retained the forward cursor");
        Equal(origin, next["startTime"]!.GetValue<long>(), "successor polls the overlapping minute");
        pages[0]!["title"] = "Second";
        pages[0]!["visits"]!.AsArray().Add(Visit("new", origin + 20_000));
        pages[0]!["visits"]!.AsArray().Add(Visit("500001", origin - 30_000));
        next["pages"] = pages;
        await second.Deliver(2, "history", "range", next);
        await second.Deliver(3, "history", "range", next);
        await second.Deliver(4, "history", "removed", new JsonObject());
        using var db = fixture.Database();
        Equal("new,500001", Value(db, "SELECT group_concat(visit_id,',' ORDER BY seq) FROM visit"),
            "both retained old IDs deduplicate while new and late-synced IDs survive and deduplicate on replay");
        Equal(origin + 20_000, Value(db, "SELECT visited_at FROM visit WHERE visit_id='new'"), "visit retains its source timestamp");
        Equal("Second", Value(db, "SELECT title FROM page"), "changed history title");
        Equal(1L, Value(db, "SELECT count(*) FROM _coverage WHERE scope='history' AND evidence='source_records_removed'"), "history removal evidence");
        Console.WriteLine("PASS: history cursor, overlapping visits and backfill IDs across physical segments");

        static JsonObject Visit(string id, long at) => new() { ["visitId"] = id, ["visitTime"] = at };
    }

    static async Task Timeout()
    {
        using var fixture = new Fixture();
        await using var port = await fixture.Connect(TimeSpan.FromMilliseconds(250));
        using var db = fixture.Database();
        var empty = JsonNode.Parse("""{"windows":[],"tabs":[],"focusedWindowId":null}""")!;
        var observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await port.Deliver(1, "tabs", "snapshot", empty, observedAt: observedAt);
        using var deadline = new CancellationTokenSource(Fixture.Executable == null ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(135));
        while (!Equals(1L, Value(db, "SELECT count(*) FROM channel WHERE name='tabs' AND reason='snapshot_timeout' AND available=0 AND mode='snapshot'")))
            await Task.Delay(100, deadline.Token);
        Equal(0L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='snapshot_timeout'"), "outage interval remains open");
        await port.Deliver(2, "bookmarks", "snapshot", new JsonArray());
        await Task.Delay(300, deadline.Token);
        Equal(1L, Value(db, "SELECT count(*) FROM channel WHERE reason='snapshot_timeout'"), "other scopes do not close or duplicate the outage");
        await port.Deliver(3, "tabs", "snapshot", empty, observedAt: observedAt - 5000);
        Equal(0L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='snapshot_timeout'"),
            "backlogged tabs snapshot older than timeout start does not close snapshot_timeout");
        await port.Deliver(4, "tabs", "snapshot", empty, observedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Equal(1L, Value(db, """
            SELECT count(*) FROM _coverage c JOIN channel down ON down.at=c.start_at AND down.available=0
              JOIN channel up ON up.at=c.end_at AND up.available=1
            WHERE c.evidence='snapshot_timeout' AND c.scope='tabs' AND c.end_at>c.start_at
            """), "recovery appends a closed interval matching both channel transitions");
        Equal(1L, Value(db, """
            SELECT count(*) FROM browser b JOIN _coverage c ON c.evidence='snapshot_timeout' AND c.scope='tabs'
            WHERE b.focused_window='' AND b.at=c.end_at
            """), "recovery reestablishes the initial state");

        using (var disconnected = new BrowserDatabase(fixture.Store, fixture.Hello with { ProfileId = Guid.NewGuid() }, observedAt))
        {
            disconnected.SnapshotTimeout(observedAt);
            disconnected.Stop(observedAt - 100, null);
        }
        Equal(1L, Value(db, "SELECT count(*) FROM _coverage WHERE evidence='snapshot_timeout' AND start_at=end_at"),
            "shutdown closes an outstanding timeout even after a wall-clock rollback");
        Console.WriteLine("PASS: snapshot deadline, one gap during silence, and recovery on the same connection");
    }

    static async Task CorruptDatabase()
    {
        using var fixture = new Fixture();
        await using (await fixture.Connect()) { }
        var path = fixture.Paths.Single();
        var original = File.ReadAllBytes(path);
        try
        {
            File.WriteAllText(path, "invalid database contents");
            await using var port = await fixture.Connect(expectedOk: false);
            Equal("invalid database contents", File.ReadAllText(path), "host preserves the corrupt segment");
            Equal(1, fixture.Paths.Length, "corruption does not fork a replacement stream");
        }
        finally { File.WriteAllBytes(path, original); }
        Console.WriteLine("PASS: opening an invalid database returns a failure without modifying it");
    }

    static async Task WebSockets()
    {
        using var fixture = new Fixture();
        var endpoint = fixture.Start(TimeSpan.FromMinutes(2), TimeSpan.FromMilliseconds(100));
        await using var first = await fixture.Connect();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(Fixture.Executable == null ? 10 : 30));
        foreach (var origin in new[] { null, "chrome-extension://wrong" })
        {
            using var socket = new ClientWebSocket();
            socket.Options.CollectHttpResponseDetails = true;
            if (origin is not null) socket.Options.SetRequestHeader("Origin", origin);
            try { await socket.ConnectAsync(endpoint, deadline.Token); throw new Exception("unexpected WebSocket upgrade"); }
            catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Forbidden) { }
            Equal(origin is not null, File.Exists(new Store(fixture.Store).ExtensionRefused), "an extension from another directory leaves a mark, a web page doesn't");
        }
        await using (var duplicate = await fixture.Connect(expectedOk: false))
        {
            Equal(WebSocketMessageType.Close, (await duplicate.Receive(deadline.Token)).Type, "duplicate profile gets an error and then closes");
        }
        await using (var second = await fixture.Connect(profile: Guid.NewGuid()))
        {
            var snapshot = JsonNode.Parse("""{"tabs":[{"id":1,"windowId":1,"active":true}],"windows":[{"id":1}],"focusedWindowId":1}""")!;
            var large = snapshot.DeepClone();
            large["padding"] = new string('x', 2 * 1024 * 1024);
            await Task.WhenAll(first.Deliver(1, "tabs", "snapshot", large, fragmented: true),
                second.Deliver(1, "tabs", "snapshot", snapshot.DeepClone()));
            var download = JsonNode.Parse("""[{"id":1,"state":"in_progress","totalBytes":-1}]""")!;
            var bookmark = JsonNode.Parse("""[{"id":"1","title":"one"}]""")!;
            foreach (var connection in new[] { first, second })
            {
                await connection.Deliver(2, "downloads", "snapshot", download);
                await connection.Deliver(3, "bookmarks", "snapshot", bookmark);
            }
            foreach (var kind in new[] { "browser", "window", "tab", "download", "bookmark" })
                Equal(2, fixture.Latest(kind).Count, $"{kind} keys are independent for identical Chrome IDs");
            Equal(true, fixture.Latest("download").Values.All(d => d.Unknown.Contains("total_bytes")), "unknown Chrome byte counts");
            await second.Deliver(4, "tabs", "snapshot", JsonNode.Parse("""{"tabs":[],"windows":[]}""")!);
            await second.Deliver(5, "downloads", "snapshot", new JsonArray());
            await second.Deliver(6, "bookmarks", "snapshot", new JsonArray());
            Equal(fixture.Tab(1), fixture.Latest("tab").Keys.Single(), "other profile cannot remove the first tab");
            Equal(fixture.Item("1"), fixture.Latest("download").Keys.Single(), "other profile cannot erase the first download");
            Equal(fixture.Item("1"), fixture.Latest("bookmark").Keys.Single(), "other profile cannot remove the first bookmark");
            var history = await second.Exchange(new JsonObject { ["type"] = "history_poll" });
            Equal(true, history["history"] is not null, "history poll returns a range");
            await first.Heartbeat(deadline.Token);
            await second.Heartbeat(deadline.Token);
            using var database = fixture.Database();
            Equal(2L, Value(database, "SELECT COUNT(*) FROM _runs WHERE stop_reason IS NULL"), "two profile runs are active concurrently");
        }
        using var remaining = fixture.Database();
        Equal(1L, Value(remaining, "SELECT COUNT(*) FROM _runs WHERE stop_reason='completed'"), "closing one socket completes only its run");
        Console.WriteLine("PASS: loopback WebSocket Origin rejects missing and wrong origins; concurrent profiles, duplicate lock, fragmented delivery, history and heartbeats");
    }

    static async Task Termination()
    {
        using var fixture = new Fixture(instancePort: true);
        await using var first = await fixture.Connect();
        await using var second = await fixture.Connect(profile: Guid.NewGuid());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using (var conflict = fixture.StartProcess())
        {
            try
            {
                var diagnostics = conflict.StandardError.ReadToEndAsync(deadline.Token);
                await conflict.WaitForExitAsync(deadline.Token);
                Equal(1, conflict.ExitCode, "an occupied port exits nonzero");
                var message = await diagnostics;
                Equal(true, message.Contains($"port {fixture.Instance.BrowserPort}") && message.Contains(fixture.Instance.Name),
                    "bind failure names the instance and port");
            }
            finally
            {
                if (!conflict.HasExited) { conflict.Kill(); await conflict.WaitForExitAsync(); }
            }
        }
        if (fixture.Process is not null && Fixture.Executable is not null)
        {
            using var heartbeat = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await Task.WhenAll(first.Heartbeat(heartbeat.Token), second.Heartbeat(heartbeat.Token));
            Console.WriteLine("PASS: Native AOT WebSockets send the production 20-second heartbeat");
        }
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var elapsed = Stopwatch.StartNew();
        Equal(true, TerminationSignal.Send(fixture.Process!), "signal reached the receiver");
        await Task.WhenAll(first.ExpectClose(shutdown.Token), second.ExpectClose(shutdown.Token));
        if (fixture.Process is { } process)
        {
            await process.WaitForExitAsync(shutdown.Token);
            Equal(0, process.ExitCode, "SIGTERM exits successfully");
        }
        using var database = fixture.Database();
        Equal(2L, Value(database, "SELECT COUNT(*) FROM _runs WHERE stop_reason='completed' AND error IS NULL"), "shutdown completes all runs");
        Console.WriteLine($"PASS: bind diagnostics and shutdown closed both sockets and completed both runs in {elapsed.ElapsedMilliseconds} ms");
    }

    static object? Value(SqliteConnection db, string sql)
    {
        using var statement = db.CreateCommand();
        statement.CommandText = sql;
        var value = statement.ExecuteScalar();
        return value is DBNull ? null : value;
    }
    static void Execute(SqliteConnection db, string sql)
    {
        using var statement = db.CreateCommand();
        statement.CommandText = sql;
        statement.ExecuteNonQuery();
    }
    static void Equal(object? expected, object? actual, string reason)
    {
        if (!Equals(expected, actual)) throw new Exception($"{reason}: expected {expected ?? "NULL"}, got {actual ?? "NULL"}");
    }

    sealed class Fixture(bool instancePort = false) : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("orisumi-browser-");
        private readonly Guid profileId = Guid.NewGuid();
        private readonly Guid queueId = Guid.NewGuid();
        private readonly Guid browserSession = Guid.NewGuid();
        private readonly CancellationTokenSource stop = new();
        private Task? server;
        private Uri? endpoint;
        private Task<string>? diagnostics;
        internal static string HostIdentity { get; set; } = BrowserDatabase.Collector.Identity;
        internal static string? Executable { get; set; }
        internal Instance Instance { get; private set; } = null!;
        internal Process? Process { get; private set; }
        internal string Store => directory.FullName;


        private bool UseProcess => instancePort || Executable != null;
        internal BrowserDatabase.Hello Hello => new(profileId, queueId, browserSession, BrowserDatabase.Collector.Identity, "chrome");
        internal string SessionKey => $"{profileId}/{browserSession}";
        internal string Tab(int id) => $"{SessionKey}/t/{id}";
        internal string Item(string id) => $"chrome/{profileId}/{id}";
        internal string XPath => SitePath("x");
        internal string SitePath(string source)
        {
            var store = new Store(Store);
            return store.LatestSegments("facts", source, store.FactStreams(source).Single()).Single().Path;
        }
        internal string[] Paths
        {
            get
            {
                var layout = new Store(Store);
                return layout.FactStreams("browser").SelectMany(stream => layout.Segments("facts", "browser", stream))
                    .Select(s => s.Path).ToArray();
            }
        }

        internal IReadOnlyDictionary<string, SegmentState> Latest(string kind) => SegmentFolder.FoldLatest(Paths, kind);

        internal string? FocusedTab()
        {
            var window = Latest("browser")[SessionKey].Values.GetValueOrDefault("focused_window") as string;
            return string.IsNullOrEmpty(window) ? window : Latest("window").GetValueOrDefault(window)?.Values.GetValueOrDefault("active_tab") as string;
        }

        internal Uri Start(TimeSpan? interval = null, TimeSpan? heartbeat = null)
        {
            if (endpoint is not null) return endpoint;
            var name = "test_browser";
            if (UseProcess)
            {
                // The CLI uses its instance's fixed port. Find an unused test name for that port.
                var probes = Directory.CreateDirectory(Path.Combine(Store, "probes"));
                do
                {
                    name = "test_browser_" + Guid.NewGuid().ToString("N");
                    var probe = Instance.Create(Path.Combine(probes.FullName, name), name);
                    if (IsFree(probe.BrowserPort)) break;
                } while (true);
            }
            Instance = Instance.Create(Store, name);
            var port = UseProcess ? Instance.BrowserPort : FreePort();
            endpoint = new Uri($"ws://127.0.0.1:{port}/");
            if (UseProcess)
            {
                Process = StartProcess();
                diagnostics = Process.StandardError.ReadToEndAsync();
            }
            else
                server = BrowserServer.Run(Instance, port, interval ?? TimeSpan.FromMinutes(2),
                    heartbeat ?? TimeSpan.FromSeconds(20), stop.Token);
            return endpoint;
        }

        internal Process StartProcess()
        {
            var managed = Path.GetFullPath("Host/Cli/bin/Debug/net11.0/orisumi.dll");
            var start = new ProcessStartInfo(Executable ?? RunProcess.Dotnet)
            {
                UseShellExecute = false, RedirectStandardError = true,
            };
            if (Executable is null) start.ArgumentList.Add(managed);
            foreach (var argument in new[] { "--store", Store, "browser", "capture" }) start.ArgumentList.Add(argument);
            return System.Diagnostics.Process.Start(start)!;
        }

        internal async Task<Connection> Connect(TimeSpan? interval = null, bool expectedOk = true, Guid? profile = null,
            Action<JsonObject>? configureOpen = null, Guid? sessionId = null)
        {
            var address = Start(interval);
            if (server?.IsCompleted == true) await server;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (UseProcess)
                while (true)
                {
                    if (Process!.HasExited) throw new IOException(await diagnostics!);
                    using var tcp = new TcpClient();
                    try { await tcp.ConnectAsync(IPAddress.Loopback, address.Port, deadline.Token); break; }
                    catch (SocketException) { await Task.Delay(20, deadline.Token); }
                }

            var socket = new ClientWebSocket();
            var origin = "chrome-extension://" + ChromeExtension.Id(ChromeExtension.DirectoryFor(Instance));
            socket.Options.SetRequestHeader("Origin", origin);
            try { await socket.ConnectAsync(address, deadline.Token); }
            catch { socket.Dispose(); throw; }
            var session = sessionId ?? (profile.HasValue ? Guid.NewGuid() : browserSession);
            var queue = profile.HasValue ? Guid.NewGuid() : queueId;
            var connection = new Connection(socket, session);
            try
            {
                var open = new JsonObject
                {
                    ["type"] = "open", ["protocol"] = BrowserDatabase.Protocol, ["profileId"] = profile ?? profileId, ["queueId"] = queue, ["browserSession"] = session,
                    ["extensionIdentity"] = HostIdentity, ["browser"] = "chrome",
                };
                configureOpen?.Invoke(open);
                connection.OpenReply = await connection.Exchange(open, expectedOk);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        internal SqliteConnection Database(string? path = null)
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path ?? Paths.Last(), Pooling = false, DefaultTimeout = 3,
            }.ToString());
            db.Open();
            return db;
        }

        public void Dispose()
        {
            try
            {
                stop.Cancel();
                server?.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                if (Process is { HasExited: false })
                {
                    TerminationSignal.Send(Process);
                    if (!Process.WaitForExit(5000)) { Process.Kill(); Process.WaitForExit(); }
                }
                foreach (var path in Paths)
                {
                    var check = SegmentChecker.Check(path);
                    if (!check.Valid) throw new InvalidDataException($"{path}: {string.Join(", ", check.Errors)}");
                }
                if (diagnostics?.GetAwaiter().GetResult() is { Length: > 0 } error) Console.Error.Write(error);
            }
            finally
            {
                Process?.Dispose();
                stop.Dispose();
                DirectoryPaths.DeleteTreeWithSegments(directory);
            }
        }

        private static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static bool IsFree(int port)
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            try { listener.Start(); return true; }
            catch (SocketException) { return false; }
        }
    }

    sealed class Connection(ClientWebSocket socket, Guid browserSession) : IAsyncDisposable
    {
        internal JsonNode OpenReply { get; set; } = null!;

        internal async Task<JsonNode> Deliver(long sequence, string scope, string kind, JsonNode data, bool expectedOk = true,
            bool fragmented = false, long? observedAt = null)
        {
            var payload = new JsonObject { ["type"] = "delivery", ["sequence"] = sequence, ["scope"] = scope, ["kind"] = kind,
                ["data"] = data.DeepClone(), ["browserSession"] = browserSession, ["observedAtUtcMs"] = observedAt ?? 1000 + sequence };
            var reply = await Exchange(payload, expectedOk, fragmented);
            if (expectedOk && reply["sequence"]?.GetValue<long>() != sequence)
                throw new Exception("The collector must acknowledge the exact sequence");
            return reply;
        }

        internal async Task<JsonNode> Exchange(JsonObject value, bool expectedOk = true, bool fragmented = false)
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = cancellation.Token;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, FixtureJson.Default.JsonObject);
            var offset = 0;
            if (fragmented)
            {
                offset = bytes.Length / 2;
                await socket.SendAsync(bytes.AsMemory(0, offset), WebSocketMessageType.Text, false, token);
            }
            await socket.SendAsync(bytes.AsMemory(offset), WebSocketMessageType.Text, true, token);
            while (true)
            {
                var (type, reply) = await Receive(token);
                if (reply?["type"]?.GetValue<string>() == "heartbeat") continue;
                if (type != WebSocketMessageType.Text || reply?["ok"]?.GetValue<bool>() != expectedOk)
                    throw new Exception($"Unexpected WebSocket acknowledgement: {type} {reply}");
                return reply!;
            }
        }

        internal async Task<(WebSocketMessageType Type, JsonNode? Message)> Receive(CancellationToken token)
        {
            var buffer = new byte[4096];
            using var stream = new MemoryStream();
            while (true)
            {
                var frame = await socket.ReceiveAsync(buffer.AsMemory(), token);
                if (frame.MessageType == WebSocketMessageType.Close) return (frame.MessageType, null);
                stream.Write(buffer.AsSpan(0, frame.Count));
                if (frame.EndOfMessage) return (frame.MessageType, JsonNode.Parse(stream.ToArray()));
            }
        }

        internal async Task Heartbeat(CancellationToken token)
        {
            var (type, reply) = await Receive(token);
            if (type != WebSocketMessageType.Text || reply?["type"]?.GetValue<string>() != "heartbeat")
                throw new Exception($"Expected heartbeat, got {type} {reply}");
        }

        internal async Task ExpectClose(CancellationToken token)
        {
            while (true)
            {
                var (type, reply) = await Receive(token);
                if (type == WebSocketMessageType.Close && socket.CloseStatus == WebSocketCloseStatus.NormalClosure)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, token);
                    return;
                }
                if (reply?["type"]?.GetValue<string>() != "heartbeat") throw new Exception($"Expected close frame, got {type} {reply}");
            }
        }

        public async ValueTask DisposeAsync()
        {
            using (socket)
            {
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cancellation.Token);
            }
        }
    }

    [JsonSerializable(typeof(JsonObject))]
    internal sealed partial class FixtureJson : JsonSerializerContext;
}
