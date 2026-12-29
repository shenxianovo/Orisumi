using System.CommandLine;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Orisumi.Cli;
using Orisumi.Cli.Capture;
using Orisumi.Desktop;
using Orisumi.Core;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Schemas;

internal static class CaptureStatusChecks
{
    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-capture-status-");
        try
        {
            var instance = Instance.Create(Path.Combine(temp.FullName, "store '中文"), "test_status");
            var store = instance.Store;
            var baseDirectory = Directory.CreateDirectory(Path.Combine(temp.FullName, "checkout", "bin")).FullName;
            var builtIns = Platforms.Collectors(Platforms.CurrentRid).Where(store.CollectorEnabled).ToArray();
            string[] cases = ["archived", "claude", "idle", "queued", "signaled", "source_only", "sync"];
            // A source whose collector is gone still has this host's history; one known only from another device's
            // copies, or a directory a failed sync left empty, is not a collector here.
            using (OpenDatabase("source_only", "empty")) { }
            using (var replica = OpenDatabase("replica_only", "replica"))
                Execute(replica, Remote());
            Directory.CreateDirectory(Path.Combine(store.FactsRoot, "empty_only"));
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var started = now - 600_000;
            var confirmed = now - 12_000;
            using (var older = OpenDatabase("archived", "older"))
                Execute(older, $"""
                    PRAGMA journal_mode=WAL;
                    INSERT INTO _runs(run,started_at,collector_identity,confirmed_until_at,stopped_at,stop_reason,error) VALUES (8, {started}, NULL, NULL, NULL, NULL, NULL),
                        (7, {started - 3}, NULL, NULL, NULL, NULL, NULL), (6, {started - 5}, NULL, NULL, NULL, NULL, NULL),
                        (5, {started - 7}, NULL, NULL, NULL, NULL, NULL), (4, {started - 9}, NULL, NULL, NULL, NULL, NULL),
                        (3, {started - 11}, NULL, NULL, NULL, NULL, NULL);
                    INSERT INTO _coverage(seq,run,start_at,detail,scope,mode,evidence) VALUES
                        (6, 8, {now - 1000}, 'older recent', 'fixture scope', 'read', 'read_failed'), (5, 8, {now - 3_660_001}, 'older 1', 'read', 'read', 'read_failed'),
                        (4, 8, {now - 3_660_003}, 'older 2', 'read', 'read', 'read_failed'), (3, 8, {now - 3_660_005}, 'older 3', 'read', 'read', 'read_failed'),
                        (2, 8, {now - 3_660_007}, 'older 4', 'read', 'read', 'read_failed'), (1, 8, {now - 3_660_009}, 'older oldest', 'read', 'read', 'read_failed');
                    """);
            using (var latest = OpenDatabase("archived", "latest", segment: 2))
                Execute(latest, $"""
                    INSERT INTO _runs(run,started_at,collector_identity,confirmed_until_at,stopped_at,stop_reason,error) VALUES (1, {started}, NULL, NULL, NULL, NULL, NULL),
                        (2, {started}, '0.1.0+recorded', {confirmed}, {now - 1000}, 'failed', 'fixture error'),
                        (3, {started - 2}, NULL, NULL, NULL, NULL, NULL), (4, {started - 4}, NULL, NULL, NULL, NULL, NULL),
                        (5, {started - 6}, NULL, NULL, NULL, NULL, NULL), (6, {started - 8}, NULL, NULL, NULL, NULL, NULL);
                    INSERT INTO _coverage(seq,run,start_at,detail,scope,mode,evidence) VALUES
                        (6, 2, {now - 1000}, 'latest recent', 'read', 'read', 'read_failed'), (5, 2, {now - 3_660_000}, 'latest 1', 'read', 'read', 'read_failed'),
                        (4, 2, {now - 3_660_000}, 'latest 2', 'read', 'read', 'read_failed'), (3, 2, {now - 3_660_004}, 'latest 3', 'read', 'read', 'read_failed'),
                        (2, 2, {now - 3_660_006}, 'latest 4', 'read', 'read', 'read_failed'), (1, 2, {now - 3_660_008}, 'latest 5', 'read', 'read', 'read_failed');
                    """);
            // The archived stream's earlier segment contains an unfinished copy of the same run.
            using (var previous = OpenDatabase("archived", "latest", segment: 1))
                Execute(previous, $"INSERT INTO _runs(run,started_at,collector_identity) VALUES(2,{started},'0.1.0+recorded')");
            using (var stale = OpenDatabase("signaled", "stale"))
                Execute(stale, $"""
                    INSERT INTO _runs(run,started_at,collector_identity,confirmed_until_at,stopped_at,stop_reason,error) VALUES (1, {started}, NULL, NULL, NULL, NULL, NULL);
                    INSERT INTO _coverage(seq,run,start_at,detail,scope,mode,evidence) VALUES (1, 1, {now - 1000}, 'stale read', 'read', 'read', 'read_failed');
                    """);
            using (var failed = OpenDatabase("sync", "failed"))
                Execute(failed, $"""
                    INSERT INTO _runs(run,started_at,collector_identity,confirmed_until_at,stopped_at,stop_reason,error) VALUES (1, {started}, NULL, NULL, {now - 1000}, 'failed', 'failed before unloading');
                    """);
            // A copy from another Mac with a newer failed run must not stand in for the collector here.
            using (var copied = OpenDatabase("claude", "copied"))
                Execute(copied, $"""
                    {Remote()};
                    INSERT INTO _runs(run,started_at,collector_identity,confirmed_until_at,stopped_at,stop_reason,error) VALUES (1, {now - 2000}, NULL, NULL, {now - 1000}, 'failed', 'copied failure');
                    INSERT INTO _coverage(seq,run,start_at,detail,scope,mode,evidence) VALUES (1, 1, {now - 1000}, 'copied read', 'read', 'read', 'read_failed');
                    """);
            using var live = OpenDatabase("claude", "live");
            Execute(live, $"""
                PRAGMA journal_mode=WAL;
                PRAGMA wal_autocheckpoint=0;
                INSERT INTO _runs(run,started_at,collector_identity,confirmed_until_at,stopped_at,stop_reason,error) VALUES (1, {started}, '0.2.0+fixture', {confirmed}, NULL, NULL, NULL);
                INSERT INTO _coverage(seq,run,start_at,detail,scope,mode,evidence) VALUES (1, 1, {now + 3_600_000}, 'future rollback', 'read', 'read', 'read_failed');
                """);

            using var output = new StringWriter();
            var command = Commands.Create(new DesktopServices(
                current => new StatusJobs(current.Name == "test_status"),
                _ => throw new Exception("Status requested installation services")), output, baseDirectory);
            var queries = Commands.Create(null, output, baseDirectory);
            static bool OmitsOnly(Command full, Command limited, params string[] omitted)
            {
                var all = full.Subcommands.Select(c => c.Name).ToHashSet();
                var available = limited.Subcommands.Select(c => c.Name).ToHashSet();
                return available.IsSubsetOf(all) && all.Except(available).ToHashSet().SetEquals(omitted);
            }
            Check(OmitsOnly(command, queries, "install", "update") &&
                OmitsOnly(command.Subcommands.Single(c => c.Name == "capture"), queries.Subcommands.Single(c => c.Name == "capture"),
                    "start", "stop", "status", "today"), "only desktop operations require supervision");
            var before = Entries(store.Root);
            Check(await Invoke("describe") == 0, "describe succeeds");
            using var description = JsonDocument.Parse(output.ToString());
            var buildIdentity = description.RootElement.GetProperty("identity").GetString()!;

            Check(await Invoke("capture", "status", "--store", store.Root) == 0, "text status succeeds for mixed collector states");
            var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Where((line, i) => i == 0 || cases.Any(name => line.StartsWith($"  {name}:"))).ToArray();
            Check(lines.Length == 8 && lines[0] == $"test_status ({store.Root}) Orisumi dev · {buildIdentity[..8]}, health attention", "text header and one line per collector");
            Check(lines[1].StartsWith("  archived: not_loaded, started ") && Regex.IsMatch(lines[1], @"confirmed \d+[smhd] ago") &&
                lines[1].EndsWith("stopped (failed), failures (1h) 2 [not_installed, run_failed]"),
                "text reports stopped run, freshness, failures and problem codes");
            Check(lines[2].Contains("claude: running (pid 4321), started") &&
                lines[3].Contains("idle: waiting (last exit 17), no run") &&
                lines[4].Contains("queued: spawn scheduled, no run") &&
                lines[5].Contains("signaled: waiting (last exit terminated by signal), started") &&
                lines[2].EndsWith("failures (1h) 0"), "text reports agent details and omits empty problems");
            Check(lines[6].Contains("source_only: not_loaded, no run") &&
                lines[7].Contains("sync: not_loaded, started"), "text reports observation-only and stopped collectors");
            Check(!lines.Any(line => line.StartsWith("  x ")), "sources written by another collector are not listed as collectors");

            var beforeJson = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Check(await Invoke("--store", store.Root, "capture", "status", "--json") == 0, "JSON status succeeds with a recursive store option");
            using var report = JsonDocument.Parse(output.ToString());
            var status = report.RootElement;
            Check(status.GetProperty("instance").GetString() == instance.Name && status.GetProperty("store").GetString() == store.Root &&
                status.GetProperty("build_identity").GetString() == buildIdentity, "JSON instance identity matches describe");
            var generated = status.GetProperty("generated_at_utc_ms").GetInt64();
            Check(generated >= beforeJson && generated <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "JSON reports its generation time in UTC milliseconds");
            Check(status.GetProperty("health").GetString() == "attention", "mixed collector health is attention");
            CheckProperties(status, "instance", "store", "build_identity", "collectors", "generated_at_utc_ms", "health", "version", "channel", "display_version", "source");
            Check(status.GetProperty("version").ValueKind == JsonValueKind.Null && status.GetProperty("source").ValueKind == JsonValueKind.Null,
                "status without an installed manifest has no release version or deployment source");
            var all = status.GetProperty("collectors").EnumerateArray().ToArray();
            Check(all.Select(item => item.GetProperty("name").GetString()).SequenceEqual(cases.Union(builtIns).Order(StringComparer.Ordinal)),
                "status lists the enabled built-ins, local history and registered sources in order");
            var collectors = all.Where(item => cases.Contains(item.GetProperty("name").GetString())).ToArray();
            var run = collectors[0].GetProperty("run");
            Check(run.GetProperty("run_id").GetInt64() == 2 && run.GetProperty("started_at_utc_ms").GetInt64() == started &&
                run.GetProperty("collector_identity").GetString() == "0.1.0+recorded" &&
                run.GetProperty("confirmed_until_utc_ms").GetInt64() == confirmed &&
                run.GetProperty("stopped_at_utc_ms").GetInt64() == now - 1000 && run.GetProperty("stop_reason").GetString() == "failed" &&
                run.GetProperty("error").GetString() == "fixture error" &&
                collectors[0].GetProperty("read_failures_last_hour").GetInt64() == 2, "JSON reports newest run and aggregates recent failures");
            Check(Agent(1).GetProperty("state").GetString() == "running" && Agent(1).GetProperty("pid").GetInt32() == 4321 &&
                Agent(1).GetProperty("last_exit_code").ValueKind == JsonValueKind.Null &&
                collectors[1].GetProperty("run").GetProperty("confirmed_until_utc_ms").GetInt64() == confirmed, "running agent and committed WAL data are visible");
            Check(Agent(2).GetProperty("state").GetString() == "waiting" && Agent(2).GetProperty("last_exit_code").GetInt32() == 17 &&
                Agent(3).GetProperty("state").GetString() == "spawn scheduled" && Agent(3).GetProperty("last_exit_code").ValueKind == JsonValueKind.Null &&
                Agent(4).GetProperty("last_exit_code").GetString() == "terminated by signal", "raw states and numeric, null and text exit codes");
            Check(Agent(5).GetProperty("state").GetString() == "not_loaded" && collectors[5].GetProperty("build_identity").ValueKind == JsonValueKind.Null &&
                collectors[5].GetProperty("run").ValueKind == JsonValueKind.Null && Agent(6).GetProperty("state").GetString() == "not_loaded" &&
                collectors[6].GetProperty("build_identity").GetString() == buildIdentity, "stopped agents and absent versions and runs");

            CheckProperties(collectors[0], "name", "build_identity", "agent", "run", "read_failures_last_hour", "health", "problems",
                "recent_runs", "recent_read_failures", "drift");
            CheckProperties(collectors[0].GetProperty("drift"), "broken", "additive", "silent");
            CheckProperties(Agent(0), "state", "pid", "last_exit_code");
            string[] runProperties = ["run_id", "started_at_utc_ms", "collector_identity", "confirmed_until_utc_ms",
                "stopped_at_utc_ms", "stop_reason", "error"];
            CheckProperties(run, runProperties);
            var recentRuns = collectors[0].GetProperty("recent_runs").EnumerateArray().ToArray();
            Check(recentRuns.Select(item => (item.GetProperty("stream").GetString(), item.GetProperty("run_id").GetInt64()))
                .SequenceEqual([(Id("latest"), 2L), (Id("latest"), 1L), (Id("older"), 8L), (Id("latest"), 3L), (Id("older"), 7L)]),
                "five newest runs merge both streams with stream order then descending local IDs on ties");
            CheckProperties(recentRuns[0], [.. runProperties, "stream"]);
            Check(runProperties.All(field => JsonElement.DeepEquals(run.GetProperty(field), recentRuns[0].GetProperty(field))),
                "latest run fields match the first history entry");

            var recentFailures = collectors[0].GetProperty("recent_read_failures").EnumerateArray().ToArray();
            Check(recentFailures.Select(item => (item.GetProperty("stream").GetString(), item.GetProperty("error").GetString()))
                .SequenceEqual([(Id("latest"), "latest recent"), (Id("older"), "older recent"), (Id("latest"), "latest 1"), (Id("latest"), "latest 2"),
                    (Id("older"), "older 1"), (Id("older"), "older 2"), (Id("latest"), "latest 3"), (Id("older"), "older 3"), (Id("latest"), "latest 4"), (Id("older"), "older 4")]),
                "ten newest read failures merge both streams and include earlier than one hour");
            CheckProperties(recentFailures[0], "observed_at_utc_ms", "run_id", "scope", "error", "stream");
            Check(recentFailures[0].GetProperty("observed_at_utc_ms").GetInt64() == now - 1000 &&
                recentFailures[0].GetProperty("run_id").GetInt64() == 2 && recentFailures[0].GetProperty("scope").GetString() == "read" &&
                recentFailures[1].GetProperty("run_id").GetInt64() == 8 && recentFailures[1].GetProperty("scope").GetString() == "fixture scope",
                "read failures include their timestamps, run IDs and nullable scopes");
            Check(collectors[5].GetProperty("recent_runs").GetArrayLength() == 0 &&
                collectors[5].GetProperty("recent_read_failures").GetArrayLength() == 0, "empty histories serialize as arrays");
            Check(collectors[1].GetProperty("recent_runs").EnumerateArray().All(item => item.GetProperty("stream").GetString() == Id("live")) &&
                collectors[1].GetProperty("read_failures_last_hour").GetInt64() == 0 &&
                collectors[1].GetProperty("recent_read_failures").GetArrayLength() == 1,
                "copies from other hardware are excluded and future rollback failures are not counted in last hour");
            CheckHealth(collectors[0], "attention", "not_installed", "run_failed");
            CheckHealth(collectors[1], "ok");
            CheckHealth(collectors[2], "attention", "not_installed", "not_running");
            CheckHealth(collectors[3], "attention", "not_installed", "not_running");
            CheckHealth(collectors[4], "attention", "not_installed", "not_running", "stale");
            CheckHealth(collectors[5], "attention", "not_installed");
            CheckHealth(collectors[6], "stopped", "not_loaded", "run_failed");
            Console.WriteLine("PASS: JSON health, ordered problem codes, recent runs and recent read failures across streams");

            Check(before.SequenceEqual(Entries(store.Root)),
                "status creates no files or directories in the store");
            Console.WriteLine("PASS: text and JSON status merge installed collectors, jobs and observations, including stopped and live WAL runs");

            var overall = Instance.Create(Path.Combine(temp.FullName, "overall"), "test_status_overall");
            var overallStore = overall.Store;
            Check(CaptureHealth.Overall([]) == "ok", "no collectors");
            StatusJobs.Running = [];
            await CheckOverall("stopped");
            StatusJobs.Running.Add("claude");
            await CheckOverall("attention");
            StatusJobs.Running.UnionWith(builtIns);
            using var healthyRun = OpenDatabase("claude", "healthy", overallStore);
            Execute(healthyRun, $"""
                INSERT INTO _runs(run,started_at,collector_identity,confirmed_until_at,stopped_at,stop_reason,error) VALUES (1, {started}, NULL, NULL, {started + 10_000}, 'completed', NULL);
                """);
            await CheckOverall("ok");
            Execute(healthyRun, $"INSERT INTO _runs(run,started_at,collector_identity,confirmed_until_at,stopped_at,stop_reason,error) VALUES (2, {now - 60_000}, NULL, {started}, NULL, NULL, NULL)");
            await CheckOverall("ok");
            Console.WriteLine("PASS: empty, stopped, mixed and healthy stores, including completed runs and fresh starts");

            // Run 2 started a minute ago. A process restarted after a failed exit is fine once it has started a run.
            StatusJobs.Collecting = new SavedJob("claude", false, true, "running", 4321, JsonValue.Create(1), now - 5_000);
            await CheckOverall("attention", ["restarting"]);
            StatusJobs.Collecting = StatusJobs.Collecting with { LastExitCode = JsonValue.Create("terminated by signal") };
            await CheckOverall("attention", ["restarting"]);
            StatusJobs.Collecting = StatusJobs.Collecting with { StartedAtUtcMs = now - 120_000 };
            await CheckOverall("ok", []);
            StatusJobs.Collecting = StatusJobs.Collecting with { LastExitCode = JsonValue.Create(0), StartedAtUtcMs = now - 5_000 };
            await CheckOverall("ok", []);
            StatusJobs.Collecting = StatusJobs.Collecting with { LastExitCode = JsonValue.Create(1), StartedAtUtcMs = null };
            await CheckOverall("ok", []);
            // Started and never stopped, but its supervisor is gone.
            StatusJobs.Collecting = new SavedJob("claude", true, false, "not_loaded", null, null);
            await CheckOverall("attention", ["not_running"]);
            StatusJobs.Collecting = null;
            Console.WriteLine("PASS: a process restarted after a failed exit needs attention until it starts a run");

            // Both views of one snapshot, with a real channel that changes state within one millisecond.
            var clock = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 180_000;
            using (var desktop = new SegmentStreamWriter(overallStore.Root, DesktopSchema.For(Platforms.Current), "fixture", clockUtcMs: () => clock))
            {
                clock += 179_000;
                desktop.Run(run => run.WriteCoverage("input", "read", clock, clock, "read_failed", "fixture"));
                await CheckChannels("ok");
                foreach (var reason in new[] { "session_paused", "session_inactive", "system_sleep", "no_focused_window" })
                {
                    desktop.Run(run => run.WriteChannel(clock - 90_000, "input", 0, reason: reason));
                    await CheckChannels("ok");
                }
                desktop.Run(run =>
                {
                    run.WriteChannel(clock - 60_000, "input", 1);
                    run.WriteChannel(clock - 60_000, "input", 0, reason: "permission_denied");
                    return run.WriteChannel(clock, "input", mode: "notify");
                });
                await CheckChannels("attention");
                await CheckOverall("attention", ["channel_down"]);
                Check(await Invoke("capture", "today", "--store", overallStore.Root) == 0, "today succeeds");
                using var result = JsonDocument.Parse(output.ToString());
                Check(result.RootElement.GetProperty("build_identity").GetString() == buildIdentity &&
                    result.RootElement.GetProperty("health").GetString() == "attention" &&
                    result.RootElement.GetProperty("collectors").EnumerateArray().Single(c => c.GetProperty("name").GetString() == Platforms.Current)
                        .GetProperty("state").GetString() == "channel_down", "today reports the same build and channel problem");
                desktop.Run(run => run.WriteChannel(clock - 60_000, "input", 1));
                await CheckChannels("ok");
                desktop.Run(run => run.WriteChannel(clock, "input", 0, reason: "permission_denied"));
                await CheckChannels("ok");
            }
            Check(CaptureHealth.DownReason("unavailable", "lost", 0, 59_999) is null &&
                CaptureHealth.DownReason("unavailable", "lost", 0, 60_000) == "lost", "a channel is down at exactly one minute");
            Console.WriteLine("PASS: channel health agrees across status and today");

            async Task CheckChannels(string expected)
            {
                var snapshot = await CaptureStatus.Read(overall, new StatusJobs(false), default);
                var day = CaptureToday.Read(overallStore, snapshot, TimeZoneInfo.Utc);
                Check(snapshot.Health == expected && day.Health == expected &&
                    snapshot.Collectors.Select(c => (c.Name, c.Health)).SequenceEqual(day.Collectors.Select(c => (c.Name, c.Health))),
                    $"status and today agree on every collector and overall health ({expected})");
                var device = snapshot.Collectors.Single(c => c.Name == Platforms.Current);
                var source = day.Collectors.Single(c => c.Name == Platforms.Current);
                Check(device.Health == expected && device.ReadFailuresLastHour == 1 &&
                    (expected == "attention"
                        ? device.Problems is ["channel_down"] && source is { State: "channel_down", Channel: "input" } &&
                            source.Channels.Single(c => c.Scope == "input").Down == "permission_denied"
                        : device.Problems.Count == 0 && source.Channel is null && source.Channels.All(c => c.Down is null)),
                    $"the desktop reports {expected} with a failed read");
                Check(day.Collectors.Single(c => c.Name == "browser") is { State: "waiting", Health: "ok" },
                    "the receiver waits for a browser connection in good health");
            }

            var browser = Instance.Create(Path.Combine(temp.FullName, "browser"), "browser_test").Store;
            var browserClock = now - 601_000;
            using var connection = new SegmentStreamWriter(browser.Root, BrowserSchema.Schema, "browser-v1", clockUtcMs: () => browserClock);
            browserClock = now - 30_000;
            connection.Run(_ => 0);
            var xClock = now - 600_000;
            using (var x = new SegmentStreamWriter(browser.Root, XSchema.Schema, "v1", clockUtcMs: () => xClock))
            {
                await BrowserHealth(0, 0);
                xClock = now;
                x.Run(r =>
                {
                    var probe = new DriftProbe(r, "Example");
                    probe.Variant("operation", "Example");
                    probe.Broken("hook");
                    return r.WriteCoverage("x", "read", now, now, "read_failed", "fixture");
                });
            }
            connection.Run(r => r.WriteChannel(now - 90_000, "tabs", 0, "snapshot", "snapshot_timeout"));
            await BrowserHealth(1);
            using (var x = new SegmentStreamWriter(browser.Root, XSchema.Schema, "v2")) x.Run(_ => 0);
            await BrowserHealth(0, channelDown: true);
            connection.Run(r => r.WriteChannel(browserClock, "tabs", 1));
            await BrowserHealth(0);
            using (var site = new SegmentStreamWriter(browser.Root, BilibiliSchema.Schema, "v1"))
                site.Run(r =>
                {
                    new DriftProbe(r, "view").Variant("endpoint", "view");
                    return r.WriteCoverage("bilibili", "read", now, now, "read_failed", "fixture");
                });
            await BrowserHealth(0, 2);
            Console.WriteLine("PASS: site streams contribute failures and drift while only browser runs determine freshness");

            async Task BrowserHealth(int broken, int failures = 1, bool channelDown = false)
            {
                Check(await Invoke("capture", "status", "--json", "--store", browser.Root) == 0, "browser status");
                using var json = JsonDocument.Parse(output.ToString());
                var collector = json.RootElement.GetProperty("collectors").EnumerateArray().Single(item => item.GetProperty("name").GetString() == "browser");
                var drift = collector.GetProperty("drift");
                if (broken != 0) CheckHealth(collector, "attention", "drift_broken");
                else if (channelDown) CheckHealth(collector, "attention", "channel_down");
                else CheckHealth(collector, "ok");
                Check(collector.GetProperty("name").GetString() == "browser" && collector.GetProperty("read_failures_last_hour").GetInt64() == failures &&
                    collector.GetProperty("run").GetProperty("collector_identity").GetString() == "browser-v1" &&
                    collector.GetProperty("run").GetProperty("confirmed_until_utc_ms").GetInt64() == browserClock &&
                    collector.GetProperty("recent_runs").GetArrayLength() == 1 &&
                    collector.GetProperty("recent_read_failures").GetArrayLength() == 0 &&
                    drift.GetProperty("broken").GetInt32() == broken && drift.GetProperty("additive").GetInt32() == failures &&
                    drift.GetProperty("silent").GetInt32() == 0, "local site diagnostics roll up to browser");
            }

            var checkout = Path.GetDirectoryName(baseDirectory)!;
            File.WriteAllText(Path.Combine(checkout, "Orisumi.slnx"), "<Solution />");
            await Expect<DirectoryNotFoundException>("instance.json", ["capture", "status"]);
            Check(!Directory.Exists(Path.Combine(checkout, "app")), "implicit status does not initialize a checkout store");
            Console.WriteLine("PASS: status stays read-only");

            var mistyped = Path.Combine(temp.FullName, "mistyped");
            foreach (var arguments in new[] { new[] { "day" }, ["capture", "coverage", "--from", "2026-01-01T00:00:00Z", "--to", "2026-01-02T00:00:00Z"],
                ["export", Path.Combine(temp.FullName, "export")] })
                Check(await Invoke([.. arguments, "--store", mistyped]) != 0 && !Directory.Exists(mistyped), $"{arguments[0]} refuses a store that does not exist");
            Check(await Invoke("day", "--store", overallStore.Root) == 0, "an existing store is accepted");
            Console.WriteLine("PASS: an explicit store must exist");

            JsonElement Agent(int index) => collectors[index].GetProperty("agent");

            async Task CheckOverall(string health, string[]? problems = null)
            {
                Check(await Invoke("capture", "status", "--json", "--store", overallStore.Root) == 0, "overall status succeeds");
                using var result = JsonDocument.Parse(output.ToString());
                var collectors = result.RootElement.GetProperty("collectors").EnumerateArray().ToArray();
                Check(result.RootElement.GetProperty("health").GetString() == health && collectors.Length == builtIns.Length &&
                    (problems is null || collectors.SelectMany(collector => collector.GetProperty("problems").EnumerateArray().Select(item => item.GetString()))
                        .SequenceEqual(problems)), $"overall health is {health} with {builtIns.Length} collectors and problems [{string.Join(", ", problems ?? [])}]");
            }

            SqliteConnection OpenDatabase(string source, string name, Store? destination = null, int segment = 1)
            {
                var target = destination ?? store;
                var path = target.SegmentFile("facts", source, Id(name), new(segment, new(2026, 1, 1)));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string seed;
                using (var template = new SegmentStreamWriter(Path.Combine(temp.FullName, "seed"), new("facts", source, []), "fixture"))
                    seed = template.CurrentPath;
                File.Copy(seed, path);
                var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                connection.Open();
                Execute(connection, $"UPDATE _segment SET stream_id='{Id(name)}', segment_no={segment}; DELETE FROM _runs");
                return connection;
            }

            Task<int> Invoke(params string[] arguments)
            {
                output.GetStringBuilder().Clear();
                return command.Parse(arguments).InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
            }

            async Task Expect<T>(string message, string[] arguments) where T : Exception
            {
                try { await Invoke(arguments); }
                catch (T error) when (error.Message.Contains(message)) { return; }
                throw new Exception($"Expected {typeof(T).Name} containing {message}");
            }
        }
        finally { DirectoryPaths.DeleteTreeWithSegments(temp); }

        static void CheckProperties(JsonElement value, params string[] names) => Check(
            value.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).SequenceEqual(names.Order(StringComparer.Ordinal)),
            "JSON has expected properties " + string.Join(", ", names));

        static void CheckHealth(JsonElement collector, string health, params string[] problems)
        {
            var name = collector.GetProperty("name").GetString();
            Check(collector.GetProperty("health").GetString() == health, $"{name} health is {health}");
            Check(collector.GetProperty("problems").EnumerateArray().Select(item => item.GetString()).SequenceEqual(problems),
                $"{name} has expected problem codes in order");
        }

        static string Remote() => $"UPDATE _segment SET platform='{(Platforms.Current == "macos" ? "windows" : "macos")}', hardware_uuid='other-hardware'";

        static string Id(string name) => Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(name)).PadRight(32, '0');

        static void Execute(SqliteConnection db, string sql)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        // SQLite may add -wal/-shm beside a closed WAL database even on a read-only open; that is accepted.
        static string[] Entries(string path) => Directory.GetFileSystemEntries(path, "*", SearchOption.AllDirectories)
            .Where(entry => !entry.EndsWith("-wal", StringComparison.Ordinal) && !entry.EndsWith("-shm", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
    }

    sealed class StatusJobs(bool mixed) : ICollectorJobs
    {
        internal static SavedJob? Collecting;
        internal static HashSet<string> Running = [];

        public Task<IReadOnlyDictionary<string, SavedJob>> Inspect(IEnumerable<string> sources, CancellationToken token)
        {
            string[] registered = mixed ? ["idle", "queued", "signaled"] : [];
            return Task.FromResult<IReadOnlyDictionary<string, SavedJob>>(sources.Union(registered).ToDictionary(name => name, name => name switch
            {
                _ when !mixed && !Running.Contains(name) => new SavedJob(name, false, false, "not_loaded", null, null),
                _ when !mixed && name != "claude" => new SavedJob(name, false, true, "running", 1234, null),
                "claude" => Collecting ?? new SavedJob(name, false, true, "running", 4321, null),
                "idle" => new SavedJob(name, true, true, "waiting", null, JsonValue.Create(17)),
                "queued" => new SavedJob(name, true, true, "spawn scheduled", null, null),
                "signaled" => new SavedJob(name, true, true, "waiting", null, JsonValue.Create("terminated by signal")),
                _ => new SavedJob(name, false, false, "not_loaded", null, null),
            }));
        }

        public Task<string> Set(string source, JobSpec? desired, CancellationToken token) => throw new Exception("Status modified a job");
        public Task Restore(SavedJob previous, CancellationToken token) => throw new Exception("Status restored a job");
    }
}
