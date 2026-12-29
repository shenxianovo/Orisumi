using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Query;

internal static class QueryChecks
{
    internal static void Run()
    {
        // Compare a sweep with the direct definition, including repeated boundaries and nested intervals.
        Interval<int>[] intervals = [new(5, 6, 0), new(2, 10, 1), new(6, 11, 2), new(2, 3, 3), new(4, 4, 4)];
        var joined = intervals.OverlapJoin(intervals, (a, b) => (a.Value, b.Value)).ToArray();
        var expected = from a in intervals
                       from b in intervals
                       let start = Math.Max(a.Start, b.Start)
                       let end = Math.Min(a.End, b.End)
                       where start < end
                       select new Interval<(int, int)>(start, end, (a.Value, b.Value));
        Check(joined.OrderBy(s => s.Value).SequenceEqual(expected.OrderBy(s => s.Value)), "each overlapping pair exactly once");
        Check(joined.CoveredMilliseconds() == 9, "concurrent sessions count once");
        Check(!intervals.OverlapJoin(Array.Empty<Interval<int>>(), (a, b) => a.Value).Any(), "empty right input");
        Check(Intervals.Except([(0, 10), (13, 20)], [(-2, 1), (3, 5), (7, 15), (18, 20)])
            .SequenceEqual([(1L, 3L), (5L, 7L), (15L, 18L)]), "subtract holes spanning several intervals");
        var overlay = Intervals.Overlay<string>([new(0, 4, "base"), new(1, 3, "top")],
            s => s.Value == "base" ? long.MinValue : 1);
        Check(overlay.SequenceEqual([new(0, 1, "base"), new(1, 3, "top"), new(3, 4, "base")]),
            "the lowest possible rank remains below an overlay");
        var aligned = Intervals.Align<string, int>([new(0, 3, "a"), new(6, 8, "b")], [new(1, 5, 1)]);
        Check(aligned.Select(p => (p.Start, p.End, p.Left?.Value, p.Right?.Value)).SequenceEqual(
            [(0L, 1L, "a", (int?)null), (1L, 3L, "a", 1), (3L, 5L, null, 1), (6L, 8L, "b", null)]),
            "alignment keeps either side alone and skips uncovered gaps");
        Interval<int>[] episodes = [new(15, 17, 0), new(1, 10, 1), new(2, 3, 2), new(12, 13, 3)];
        Check(episodes.GroupByGap(TimeSpan.FromMilliseconds(2)).Single().CoveredMilliseconds() == 12,
            "grouping considers the longest open interval and keeps gaps");
        Check(episodes.GroupByGap(TimeSpan.FromMilliseconds(1)).Count() == 3, "the caller chooses the threshold");

        var temp = Directory.CreateTempSubdirectory("orisumi-query-");
        try
        {
            var store = new Store(temp.FullName);
            var start = DateTimeOffset.Parse("2026-07-30T12:00:00Z").ToUnixTimeMilliseconds();
            CheckEventTimes(new Store(Path.Combine(temp.FullName, "times")), start);
            CheckBrowserFocus(new Store(Path.Combine(temp.FullName, "profiles")));
            long now = start;
            var platform = HostIdentity.Read().Platform;
            using (var writer = new SegmentStreamWriter(store.Root, DesktopSchema.For(platform), "fixture", clockUtcMs: () => now))
            {
                void Set(string table, string key, params (string Name, object Value)[] fields) =>
                    writer.Run(r => r.WriteState(table, key, "set", now, null, fields.ToDictionary(p => p.Name, p => (object?)p.Value)));

                Set("process", "p", ("app_name", "Browser"), ("pid", 88));
                Set("process", "q", ("app_name", "Browser"), ("pid", 89));
                Set("focus", "", ("process", "p"));
                Set("system", "", ("afk_state", "active"));
                Set("audio_session", "a", ("output_active", 1));
                now += 10;
                Set("audio_session", "a", ("process", "p"));
                Set("audio_session", "b", ("process", "p"), ("output_active", 1));
                Set("audio_session", "c", ("process", "q"), ("output_active", 1));
                Set("audio_session", "d", ("app_name", "Browser"), ("output_active", 1));
                Set("audio_session", "e", ("app_id", "mstsc.exe"), ("output_active", 1));
                Set("system", "", ("afk_state", "idle"));
                now += 10;
                Set("system", "", ("locked", 1));
                Set("audio_session", "a", ("output_active", 0));
                now += 10;
                Set("system", "", ("locked", 0));
                writer.Run(r => r.WriteChannel(now, "audio_output", 0, reason: "unavailable"));
                now += 10;
                writer.Run(r => r.WriteChannel(now, "audio_output", 1));
                now += 10;
                Set("audio_session", "b", ("output_active", 1));
                now += 10;
                Set("focus", "", ("process", ""));
                now += 10;
                writer.Run(r => r.WriteState("focus", "", "set", now, null, null, unknownFields: ["process"]));
                now += 20;
                writer.Run(r => r.WriteChannel(now, "afk", 0, reason: "lost"));
                now -= 5;
                writer.Run(r => r.WriteChannel(now, "afk", 1));
                now += 25;
            }

            var later = DesktopQuery.Read(store, new(TimeZoneInfo.Utc, start + 60, start + 110)).Single();
            Check(!later.Outages.Any(s => s.Value == "afk"), "a later recovery after a clock rollback supersedes the outage");
            Check(later.Foreground is [{ Value.Status: ForegroundStatus.None }, { Value.Status: ForegroundStatus.Unknown }],
                "explicitly no foreground process differs from unknown");

            var range = new QueryRange(TimeZoneInfo.Utc, start + 5, start + 60);
            var desktop = DesktopQuery.Read(store, range).Single();
            var focus = desktop.Foreground.Single();
            Check(focus.Start == start + 5 && focus.Stamp!.At == start && focus.Value.Process is { Key: "p" },
                "clipping leaves the evidence timestamp intact");
            Check(desktop.Processes.Count == 2 && desktop.Processes.Single(p => p.Id == focus.Value.Process).Value.Name == "Browser",
                "a process name is not an identity");
            var first = desktop.Audio.Single(s => s.Value.Session.Key == "a" && s.Value.Active == true);
            Check(first.Start == focus.Start && first.Value.Process == focus.Value.Process &&
                first.Stamp!.Ref != focus.Stamp!.Ref, "late attribution, independent observation refs, output during active time");
            Check(desktop.Audio.Any(s => s.Value.RemoteClient) && desktop.Audio.Any(s => s.Value.Process == null),
                "remote and unidentified clients remain visible");
            Check(desktop.Audio.Any(s => s.Value.Active == false && s.Start == start + 20 && s.End == start + 30) &&
                desktop.Outages.Single(s => s.Value == "audio_output").End == start + 40 &&
                !desktop.Audio.Any(s => s.Start < start + 50 && s.End > start + 30), "silence, outage, no implicit recovery");
            Check(desktop.States.Any(s => s.Value.Name == "idle" && s.Start == start + 10 && s.End == start + 60) &&
                desktop.Presence.Any(s => s.Value.Name == "locked" && s.Start == start + 20 && s.End == start + 30),
                "raw idle and the resolved lock state are both available");
            var playing = desktop.Foreground.OverlapJoin(desktop.Audio.Where(s => s.Value.Active == true),
                (f, a) => f.Value.Process != null && f.Value.Process == a.Value.Process).Where(s => s.Value);
            var idle = desktop.Presence.Where(s => s.Value.Name == "idle");
            Check(idle.OverlapJoin(playing, (i, p) => p.Value).CoveredMilliseconds() == 20, "consumer-defined use, no double counting");
            var states = RawQuery.ReadState(store, platform + ".audio_session", range, key: "a").ToArray();
            Check(states.Single(s => s.Value.Field == "output_active" && s.Value.Value is 1L).Value.Entity == first.Value.Session,
                "the raw field and semantic interval address the same entity");
            Check(!DesktopQuery.Read(store, range, "another-device").Any(), "device filter");
            string browser;
            using (var writer = new SegmentStreamWriter(store.Root, BrowserSchema.Schema, "fixture", clockUtcMs: () => now))
                browser = writer.CurrentPath;
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = browser, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """UPDATE _runs SET host_json='{"hostName":"renamed"}'""";
                cmd.ExecuteNonQuery();
            }
            Check(ActivityQuery.Read(store, range).Single().DeviceName == "renamed" &&
                DesktopQuery.Read(store, range).Single().DeviceName == "renamed", "the browser observed the latest desktop name");
        }
        finally { DirectoryPaths.DeleteTreeWithSegments(temp); }

        Console.WriteLine("Query checks passed.");
    }

    private static void CheckEventTimes(Store store, long start)
    {
        const long hour = 3_600_000;
        var split = start + hour;
        var range = new QueryRange(QueryRange.ResolveZone("Asia/Tokyo"), start, split + hour);
        const string candidates = """[{"started_at":12345}]""";
        using (var writer = new SegmentStreamWriter(store.Root, BilibiliSchema.Schema, "fixture", clockUtcMs: () => split))
            writer.Run(r => r.WriteEvent("playback", split + 2, new Dictionary<string, object?>
            {
                ["account"] = "7", ["play_id"] = "v", ["browser_session"] = "s", ["tab_id"] = 1,
                ["started_at"] = split - 1, ["ended_at"] = split + 1, ["from_ms"] = 0, ["to_ms"] = 2,
                ["identity_candidates_json"] = candidates, ["rate"] = 1.0, ["muted"] = 0, ["visible"] = 1, ["end"] = "pause"
            }));
        var streams = FactStream.Read(store, "bilibili").ToArray();
        var halves = new[] { range with { To = split }, range with { From = split } };
        IEnumerable<EventEntry> Playback(QueryRange window) => EventQuery.Read(store, window, ["bilibili"], ["playback"], null);
        var play = Playback(range).Single();
        Check(play.At == split - 1 && halves.SelectMany(Playback).Select(e => (e.At, e.Ref)).SequenceEqual([(play.At, play.Ref)]),
            "hourly playback has the same single start and reference as the full range");
        var entries = halves.SelectMany(window => GenericReader.Entries("bilibili", streams, window)).ToArray();
        Check(entries.SequenceEqual(GenericReader.Entries("bilibili", streams, range)) && entries.Length == 1 &&
            entries[0].Kind == "playback" && entries[0].At == play.At && entries[0].Ref.ToString() == play.Ref,
            "row and event counts share a single playback time");
        Check((string?)play.Data["started_at"] == range.Format(split - 1) && (string?)play.Data["ended_at"] == range.Format(split + 1)
            && (long?)play.Data["to_ms"] == 2 && (string?)play.Data["identity_candidates_json"] == candidates,
            "format absolute columns only, retaining durations and raw JSON");
        using (var writer = new SegmentStreamWriter(store.Root, XiaomiSchema.Schema, "fixture", clockUtcMs: () => split))
            writer.Run(r => r.WriteEvent("sample", split, new Dictionary<string, object?>
            {
                ["account"] = "7", ["metric"] = "steps", ["sampled_at"] = start, ["updated_at"] = split,
                ["content"] = """{"steps":5}"""
            }));
        var sample = EventQuery.Read(store, range, ["xiaomi"], [], null).Single();
        Check((string?)sample.Data["updated_at"] == range.Format(split), "health update uses the event zone");
        foreach (var schema in new[] { ClaudeSchema.Schema, CodexSchema.Schema })
        {
            using var writer = new SegmentStreamWriter(store.Root, schema, "fixture", clockUtcMs: () => split);
            writer.Run(r =>
            {
                long Usage(long? at) => r.WriteEvent("usage", split, new Dictionary<string, object?>
                {
                    [schema.Source == "claude" ? "session" : "thread"] = "s",
                    ["response_id"] = "r", ["recorded_at"] = at
                });
                Usage(start);
                return Usage(null);
            });
            Check(halves.SelectMany(w => EventQuery.Read(store, w, [schema.Source], ["usage"], null)).Select(e => e.At)
                .SequenceEqual([start, split]), "usage falls back to observation time only for a null recording time");
        }
        using (var writer = new SegmentStreamWriter(store.Root, SyncSchema.Schema, "fixture", clockUtcMs: () => split))
            writer.Run(r => r.WriteEvent("session", split + 1, new Dictionary<string, object?>
            {
                ["session_id"] = "s", ["role"] = "client", ["peer_endpoint"] = "peer", ["outcome"] = "completed",
                ["started_at"] = split - 1, ["ended_at"] = split, ["bytes_sent"] = 0, ["bytes_received"] = 0
            }));
        Check(halves.SelectMany(w => EventQuery.Read(store, w, ["sync"], ["session"], null)).Single().At == split - 1,
            "sync sessions are assigned to the window in which they started");
    }

    private static void CheckBrowserFocus(Store store)
    {
        var boundary = DateTimeOffset.Parse("2026-08-01T00:00:00Z").ToUnixTimeMilliseconds();
        var range = new QueryRange(TimeZoneInfo.Utc, boundary - 100, boundary + 100);
        void Profile(string product, string title, long at)
        {
            var pointer = store.SegmentPointerFile("facts", "browser");
            if (File.Exists(pointer)) File.Delete(pointer);
            using var writer = new SegmentStreamWriter(store.Root, BrowserSchema.Schema, "fixture", title,
                product == "chrome" ? """{"browser":"chrome"}""" : null, clockUtcMs: () => at);
            writer.Run(r =>
            {
                var fields = new Dictionary<string, object?> { ["focused_window"] = "w" };
                if (product == "edge") fields["browser"] = product;
                r.WriteState("browser", "b", "set", at, null, fields);
                r.WriteState("window", "w", "set", at, null, new Dictionary<string, object?> { ["active_tab"] = "t" });
                return r.WriteState("tab", "t", "set", at, null, new Dictionary<string, object?> { ["title"] = title });
            });
            at = boundary + 10;
            writer.Run(r => r.WriteChannel(at, "tabs", 1));
            // A delayed confirmation cannot backdate a baseline across the missing segment.
            writer.Run(r => r.WriteCoverage("tabs", "snapshot", boundary - 10, boundary - 10, "complete"));
            at = range.To;
        }
        Profile("chrome", "old", boundary - 90);
        Profile("chrome", "new", boundary - 80);
        Profile("edge", "other", boundary - 70);
        var streams = FactStream.Read(store, "browser").ToArray();
        var tabs = BrowserQuery.Focus(streams, range, new([])).ToArray();
        var attention = ActivityQuery.AttentionFor("windows", [new(boundary, range.To, new("active"))],
            [new(boundary, boundary + 50, new(new(null, "chrome.exe"), null)),
             new(boundary + 50, range.To, new(new(null, "msedge.exe"), null))], tabs);
        Check(attention.Select(a => a.Value.Tab?.Title).SequenceEqual(["new", "other"]), "choose product before latest profile");
        var suffixes = streams.Select(s => s with { Paths = [s.Paths[1]] });
        var resumed = BrowserQuery.Focus(suffixes, range, new([])).ToArray();
        Check(resumed.Length == 3 && resumed.All(s => s.Start == boundary + 10 && s.Stamp!.At < boundary),
            "after a missing prefix, focus begins at segment creation with original observation time");
    }
}
