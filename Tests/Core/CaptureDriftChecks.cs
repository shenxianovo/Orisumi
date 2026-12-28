using System.CommandLine;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Cli;
using Orisumi.Cli.Capture;
using Orisumi.Core;

internal static class CaptureDriftChecks
{
    internal static async Task Run()
    {
        const long day = 86_400_000;
        var temp = Directory.CreateTempSubdirectory("orisumi-drift-");
        try
        {
            var store = new Store(temp.FullName);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var clock = now - 34 * day;
            var output = new StringWriter();
            var cli = Commands.Create(null, output, temp.FullName);
            SegmentStreamWriter Writer(string identity) => new(store.Root, ClaudeSchema.Schema, identity, clockUtcMs: () => clock);
            using (var writer = Writer("old"))
            {
                try
                {
                    writer.Run<int>(r =>
                    {
                        new DriftProbe(r, "log:1").Broken("event.uuid");
                        r.WriteState("session", "rolled-back", "set", clock, "replay");
                        throw new OperationCanceledException();
                    });
                }
                catch (OperationCanceledException) { }
                using (var db = Open(writer.CurrentPath))
                using (var cmd = db.CreateCommand())
                    Check((long)cmd.Scalar("SELECT (SELECT count(*) FROM _coverage)+(SELECT count(*) FROM _progress)+(SELECT count(*) FROM session)")! == 0,
                        "coverage, dedup and facts roll back together");
                foreach (var age in new[] { 32, 23, 17, 10 })
                {
                    clock = now - age * day;
                    writer.Run(r =>
                    {
                        var probe = new DriftProbe(r, "log:2", "project_logs");
                        probe.Broken("event.uuid");
                        probe.Variant("type", "next");
                        probe.Variant("type", "api-request-excluded");
                        Event(r, "assistant");
                        Event(r, "user");
                        if (age != 23) Event(r, "system");
                        return 0;
                    });
                }
                writer.Run(r =>
                {
                    foreach (var detail in new[] {
                        """{"fp":"claude:variant:type=file-history-old","path":"type","value":"file-history-old","shape":{},"at":"log:1"}""",
                        """{"fp":"claude:field:assistant.uuid","path":"assistant","value":"uuid","shape":{},"at":"log:1"}""",
                        // The declaration no longer checks this object's fields, so the old signal is settled.
                        """{"fp":"claude:field:origin.kind=peer.body","path":"origin.kind=peer","value":"body","shape":{},"at":"log:1"}""" })
                        r.WriteCoverage("project_logs", "drift", clock, clock, detail.Contains("field:") ? "unknown_field" : "unknown_variant", detail);
                    return 0;
                });
            }

            using var current = Writer("new");
            clock = now - 8 * day;
            current.Run(r =>
            {
                var probe = new DriftProbe(r, "log:3", "project_logs");
                using var row = JsonDocument.Parse("""{"a":"SECRET","b":5,"c":true,"d":["SECRET"],"e":{"/secret":1},"f":null}""");
                probe.Variant("type", "next", row.RootElement);
                probe.Variant("type", "next");
                return 0;
            });
            var early = await Items("--all");
            Check(early.Count(i => State(i) == "declared") == 3 && early.Count(i => State(i) == "earlier_build") == 1, "new declarations and old breakage");
            var open = await Items();
            var next = open.Single();
            var origin = next.GetProperty("streams").EnumerateArray().Single();
            var host = FactStream.Read(store, "claude").Single().Host;
            Check(origin.EnumerateObject().Select(p => p.Name).SequenceEqual(["stream", "device", "platform", "collector_identities"]) &&
                origin.GetProperty("device").GetString() == host.DeviceKey(current.StreamId) &&
                origin.GetProperty("platform").GetString() == host.Platform, "drift stream identity");
            Check(next.GetProperty("fp").GetString() == "claude:variant:type=next" && next.GetProperty("count").GetInt32() == 2 &&
                next.GetProperty("first_seen_utc_ms").GetInt64() == now - 32 * day && next.GetProperty("last_seen_utc_ms").GetInt64() == clock &&
                origin.GetProperty("stream").GetString() == current.StreamId &&
                origin.GetProperty("collector_identities").GetArrayLength() == 2 &&
                next.GetProperty("shape").GetProperty("e").GetString() == "obj" && !next.ToString().Contains("SECRET") && !next.ToString().Contains("/secret"),
                "latest shape, dedup by identity, filtering and no silent alert while stopped");

            clock = now - day - 60_000;
            current.Run(r =>
            {
                Event(r, "user");
                var probe = new DriftProbe(r, new string('a', 120));
                using var row = JsonDocument.Parse("{" + string.Join(",", Enumerable.Range(0, 100).Select(i => $"\"key{i}\":\"PRIVATE\"")) + "}");
                probe.Broken(new string('p', 72), row.RootElement, new string('v', 72));
                probe.Variant("type", new string('名', 900), row.RootElement);
                return 0;
            });
            using (var db = Open(current.CurrentPath))
            using (var cmd = db.CreateCommand())
                Check((long)cmd.Scalar("""
                    SELECT count(*) FROM _coverage WHERE mode='drift' AND
                    (start_at!=end_at OR length(CAST(detail AS BLOB))>512 OR NOT json_valid(detail) OR detail LIKE '%PRIVATE%')
                    """)! == 0, "hard byte cap with many keys and long labels");
            Check(!(await Items()).Any(i => i.GetProperty("severity").GetString() == "silent"), "Last confirmation older than 24 hours");
            clock = now - 1000;
            current.Run(_ => 0);
            var silent = (await Items()).Single(i => i.GetProperty("severity").GetString() == "silent");
            Check(silent.GetProperty("value").GetString() == "assistant", "Four active weeks followed by confirmed silence, excluding sparse and active variants");
            var lines = (await Invoke()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Check(lines[0].Contains("breaking") && lines[^1].Contains("additive") && lines[^2].Contains("silent"), "text severity order");
            var stream = FactStream.Read(store, "claude").Single();
            var incomplete = new CaptureDrift(now);
            incomplete.Read("claude", stream with { Missing = ["segment 000001"] }, stream.Runs());
            Check(incomplete.OpenCounts().Silent == 0, "Missing segment prevents silent");
            current.RecordReadFailure(new IOException("unreadable"));
            Check(!(await Items()).Any(i => i.GetProperty("severity").GetString() == "silent"), "Failed read prevents silent");

            using (var site = new SegmentStreamWriter(store.Root, BilibiliSchema.Schema, "browser"))
                site.Run(r =>
                {
                    var probe = new DriftProbe(r, "x.web-interface.wbi.view");
                    probe.Variant("endpoint", "x.web-interface.wbi.view");
                    probe.Variant("endpoint", "x.relation.relations");
                    probe.Field("data=x.web-interface.nav", "future");
                    probe.Variant("item", "future.items");
                    r.WriteCoverage("bilibili", "drift", clock, clock, "unknown_variant",
                        """{"fp":"bilibili:variant:item=reviewed","path":"item","value":"reviewed","shape":{},"at":"fixture","resolved":true}""");
                    return 0;
                });
            var remaining = (await Items()).Where(i => i.GetProperty("source").GetString() == "bilibili")
                .Select(i => i.GetProperty("fp").GetString()).ToHashSet();
            Check(remaining.SetEquals(["bilibili:variant:endpoint=x.web-interface.wbi.view",
                "bilibili:field:data=x.web-interface.nav.future", "bilibili:variant:item=future.items"]),
                "explicitly resolved observations and declared variants stay out of the open list");
            Check((await Invoke()).Contains("additive open bilibili:variant:endpoint=x.web-interface.wbi.view"),
                "capture drift lists unclassified Bilibili endpoints");

            string path;
            using (var remote = new SegmentStreamWriter(store.Root, XSchema.Schema, "browser"))
            {
                remote.Run(r =>
                {
                    var probe = new DriftProbe(r, "Hook");
                    probe.Broken("hook");
                    probe.Field("__typename=TweetWithVisibilityResults", "tweetInterstitial");
                    probe.Variant("__typename", "TweetUnavailable");
                    foreach (var op in new[] { "AcceptMessageRequestMutation", "DmSettingsQuery", "FinalizeXChatMediaUploadMutation",
                        "GetDangerousLinkDomainsQuery", "GetMessageRequestsPageQuery", "GetPublicKeysQuery",
                        "InitializeXChatMediaUploadMutation", "MarkMessageRequestsSeenMutation",
                        "BroadcastQuery", "BroadcastUpdateViewerSession" })
                        probe.Variant("operation", op);
                    return r.WriteCoverage("x", "drift", clock, clock, "unknown_field",
                        """{"fp":"x:field:__typename=FutureTweet.new_key","path":"__typename=FutureTweet","value":"new_key","shape":{},"at":"Likes"}""");
                });
                path = remote.CurrentPath;
            }
            using (var db = Open(path))
            using (var cmd = db.CreateCommand())
                cmd.Execute("UPDATE _segment SET platform=$p0,hardware_uuid='other'", OperatingSystem.IsMacOS() ? "windows" : "macos");
            var xOpen = (await Items()).Where(i => i.GetProperty("source").GetString() == "x")
                .Select(i => i.GetProperty("fp").GetString()).ToHashSet();
            Check(xOpen.SetEquals(["x:broken:hook", "x:field:__typename=FutureTweet.new_key",
                "x:variant:operation=BroadcastQuery", "x:variant:operation=BroadcastUpdateViewerSession"]),
                "X drift ignores declared variants/fields and keeps Broadcast operations open");
            Check((await Items()).Length == (await Items("--this-host")).Length + 4, "synced X drift is excluded only by --this-host");
            current.Stop();
            File.Delete(store.SegmentPointerFile("facts", "claude"));
            using (var other = Writer("other-host"))
            {
                path = other.CurrentPath;
                other.Run(r =>
                {
                    var probe = new DriftProbe(r, "other:1");
                    probe.Broken("event.uuid");
                    probe.Variant("type", "next");
                    return 0;
                });
            }
            using (var db = Open(path))
            using (var cmd = db.CreateCommand())
                cmd.Execute("UPDATE _segment SET platform=$p0,hardware_uuid='other'", OperatingSystem.IsMacOS() ? "windows" : "macos");
            var combined = await Items();
            foreach (var fp in new[] { "claude:broken:event.uuid", "claude:variant:type=next" })
                Check(combined.Single(i => i.GetProperty("fp").GetString() == fp).GetProperty("streams").GetArrayLength() == 2,
                    "one current break on a replica reopens the group, and additive reports fold across hosts");
            Check((await Items("--this-host")).All(i => i.GetProperty("fp").GetString() != "claude:broken:event.uuid"),
                "identity comparison stays per stream");
            Console.WriteLine("PASS: transactional drift, privacy, folding, identity changes, declarations, confirmed silence and synced streams");

            void Event(SegmentRound r, string type) => r.WriteEvent("event", clock, new Dictionary<string, object?>
            {
                ["row_type"] = type, ["session"] = "s", ["uuid"] = $"{type}-{clock}", ["is_sidechain"] = 0,
            });

            async Task<string> Invoke(params string[] args)
            {
                output.GetStringBuilder().Clear();
                Check(await cli.Parse(["capture", "drift", "--store", store.Root, .. args]).InvokeAsync() == 0, "drift command");
                return output.ToString();
            }
            async Task<JsonElement[]> Items(params string[] args)
            {
                using var json = JsonDocument.Parse(await Invoke(["--json", .. args]));
                return json.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
            }
        }
        finally { DirectoryPaths.DeleteTreeWithSegments(temp); }

        static string? State(JsonElement item) => item.GetProperty("status").GetString();
        static SqliteConnection Open(string path)
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            return db;
        }
    }
}
