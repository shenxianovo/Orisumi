using System.CommandLine;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Cli.Capture;
using Orisumi.Core;

internal static class CaptureCoverageChecks
{
    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-coverage-");
        try
        {
            var store = new Store(temp.FullName);
            var from = DateTimeOffset.Parse("2026-02-01T00:00:00Z");
            var boundary = from.ToUnixTimeMilliseconds();
            var now = boundary - 50;
            using var browser = new SegmentStreamWriter(store.Root, BrowserSchema.Schema, "fixture",
                configJson: """{"browser":"chrome","profileId":"profile"}""", clockUtcMs: () => now);
            browser.Run(r =>
            {
                r.WriteChannel(now, "tabs", 1, "notify");
                r.WriteCoverage("tabs", "snapshot", now, boundary, "snapshot_timeout", "before");
                return r.WriteCoverage("tabs", "snapshot", now, boundary + 5, "reconciliation_changed", "overlap");
            });
            now = boundary + 10;
            browser.Run(r =>
            {
                r.WriteChannel(now, "tabs", 0, reason: "lost");
                r.WriteCoverage("history", "read", boundary, boundary, "read_failed", "point");
                return r.WriteCoverage("history", "read", boundary + 20, boundary + 20, "read_failed", "after");
            });
            Check(store.LatestSegments("facts", "browser", browser.StreamId).Count == 2, "fixture rolled over");
            var remotePlatform = Platforms.Current == "macos" ? "windows" : "macos";
            string foreign;
            using (var replica = new SegmentStreamWriter(store.Root, AntigravitySchema.Schema, "remote", clockUtcMs: () => now))
                foreign = replica.CurrentPath;
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = foreign, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"UPDATE _segment SET platform='{remotePlatform}', hardware_uuid='remote'";
                cmd.ExecuteNonQuery();
            }

            using var output = new StringWriter();
            CaptureCoverage.Write(store.Root, from, from.AddMilliseconds(20), ["browser", "sync"], output);
            var sources = Sources();
            Check(sources.Select(s => Text(s, "source")).SequenceEqual(["antigravity", "browser", "sync"]), "source union");
            Check(Text(sources[0], "platform") == remotePlatform &&
                Text(sources[0], "device") == (remotePlatform == "windows" ? "windows:REMOTE" : "macos:remote") &&
                !sources[0].GetProperty("this_host").GetBoolean(), "remote stream identity");
            Check(sources.All(s => !s.TryGetProperty("hardware_uuid", out _) && !s.TryGetProperty("machine_guid", out _)),
                "coverage omits raw host identifiers");
            Check(Text(sources[0].GetProperty("evidence")[0], "scope") == "antigravity", "Antigravity run scope");
            Check(Text(sources[2], "status") == "no_stream" && Text(sources[2], "stream") == null &&
                Text(sources[2], "device") == null && Text(sources[2], "platform") == null, "missing installed stream");
            Check(Text(sources[1], "status") == "queried" && Text(sources[1], "stream") == browser.StreamId, "stream ID");
            var rows = sources[1].GetProperty("evidence").EnumerateArray().ToArray();
            Check(rows.Select(r => Text(r, "evidence")).SequenceEqual(["unconfirmed", "available", "reconciliation_changed", "read_failed", "unavailable"]),
                "one run, stitched transitions, overlap and boundary point sorted by time/scope/evidence");
            Check(rows.All(r => Text(r, "profile_id") == "profile" && Text(r, "browser") == "chrome" && r.GetProperty("run_id").GetInt64() == browser.RunId &&
                r.GetProperty("confirmed_until_utc_ms").GetInt64() == now), "run metadata on every evidence row");
            Check(Text(rows[1], "mode") == "notify" && rows[1].GetProperty("stopped_at_utc_ms").GetInt64() == now &&
                Text(rows[4], "detail") == "lost" && Text(rows[4], "mode") == "notify" &&
                rows[4].GetProperty("stopped_at_utc_ms").ValueKind == JsonValueKind.Null, "channel transitions inherit mode and end at next change or open run");
            browser.Stop();
            var cli = Commands.Create(null, output, temp.FullName);
            output.GetStringBuilder().Clear();
            Check(await cli.Parse(["capture", "coverage", "--store", store.Root, "--from", from.ToString("O"),
                "--to", from.AddMilliseconds(20).ToString("O"), "--this-host"]).InvokeAsync() == 0, "local CLI query");
            sources = Sources();
            Check(sources.All(s => s.GetProperty("this_host").GetBoolean()) &&
                sources.Any(s => Text(s, "source") == "antigravity" && Text(s, "status") == "no_stream"), "remote-only source under --this-host");
            rows = sources.Single(s => Text(s, "source") == "browser").GetProperty("evidence").EnumerateArray().ToArray();
            Check(rows.Where(r => Text(r, "evidence") is "completed" or "unavailable").All(r =>
                r.GetProperty("stopped_at_utc_ms").GetInt64() == now), "final channel ends at run stop");

            output.GetStringBuilder().Clear();
            Check(await cli.Parse(["capture", "coverage", "--store", store.Root, "--from", "2026-02-01",
                "--to", "2026-02-01", "--time-zone", "Asia/Tokyo"]).InvokeAsync() == 0, "date CLI query");
            using (var day = JsonDocument.Parse(output.ToString()))
                Check(Text(day.RootElement, "from") == "2026-02-01T00:00:00+09:00" &&
                    Text(day.RootElement, "to") == "2026-02-02T00:00:00+09:00", "inclusive local dates");
            output.GetStringBuilder().Clear();
            var exact = from.ToOffset(TimeSpan.FromHours(8)).AddTicks(1);
            Check(await cli.Parse(["capture", "coverage", "--store", store.Root, "--from", exact.ToString("O"),
                "--to", exact.AddMilliseconds(20).ToString("O")]).InvokeAsync() == 0, "exact offset CLI query");
            using (var slice = JsonDocument.Parse(output.ToString()))
                Check(slice.RootElement.GetProperty("from").GetDateTimeOffset().EqualsExact(exact) &&
                    slice.RootElement.GetProperty("to").GetDateTimeOffset().EqualsExact(exact.AddMilliseconds(20)),
                    "sub-millisecond offset bounds preserved");
            rows = Sources().Single(s => Text(s, "source") == "browser").GetProperty("evidence").EnumerateArray().ToArray();
            Check(!rows.Any(r => Text(r, "detail") == "point") && rows.Any(r => Text(r, "detail") == "after"),
                "both sub-millisecond bounds round up when matching evidence");

            // Mode-only channel rows emit method_selected and propagate mode to later availability rows;
            // clock rollbacks never emit inverted [start > stop] intervals.
            var desktopNow = boundary;
            using (var desktop = new SegmentStreamWriter(store.Root, DesktopSchema.For(Platforms.Current), "fixture", clockUtcMs: () => desktopNow))
            {
                desktop.Run(r =>
                {
                    r.WriteChannel(boundary, "window_title", mode: "ax");
                    r.WriteChannel(boundary + 5, "window_title", available: 1);
                    r.WriteChannel(boundary + 15, "afk", available: 1, mode: "poll");
                    // Clock rollback: next transition is earlier than previous.
                    return r.WriteChannel(boundary + 2, "afk", available: 0, reason: "rollback");
                });
                desktopNow = boundary + 18;
                desktop.Stop();
            }
            output.GetStringBuilder().Clear();
            CaptureCoverage.Write(store.Root, from, from.AddMilliseconds(20), [], output, thisHost: true);
            var desktopRows = Sources().Single(s => Text(s, "source") == Platforms.Current).GetProperty("evidence").EnumerateArray().ToArray();
            Check(Text(desktopRows.Single(r => Text(r, "mode") == "run"), "scope") == Platforms.Current, "run scope is the source");
            Check(desktopRows.Any(r => Text(r, "scope") == "window_title" && Text(r, "evidence") == "method_selected" && Text(r, "mode") == "ax"),
                "mode-only channel row emits method_selected");
            Check(desktopRows.Any(r => Text(r, "scope") == "window_title" && Text(r, "evidence") == "available" && Text(r, "mode") == "ax"),
                "availability row inherits mode from earlier mode-only row");
            Check(desktopRows.All(r => r.GetProperty("stopped_at_utc_ms").ValueKind == JsonValueKind.Null ||
                r.GetProperty("stopped_at_utc_ms").GetInt64() >= r.GetProperty("started_at_utc_ms").GetInt64()),
                "clock rollback never emits inverted coverage interval");
            Console.WriteLine("PASS: coverage contract, bounds, rollover, host filter, mode propagation and rollback clamping");

            JsonElement[] Sources()
            {
                using var doc = JsonDocument.Parse(output.ToString());
                return doc.RootElement.GetProperty("sources").EnumerateArray().Select(r => r.Clone()).ToArray();
            }
        }
        finally { DirectoryPaths.DeleteTreeWithSegments(temp); }

        static string? Text(JsonElement row, string key) => row.GetProperty(key).GetString();
    }
}
