using System.CommandLine;
using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Query;

internal static class RawChecks
{
    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-raw-");
        try
        {
            var store = new Store(temp.FullName);
            var start = DateTimeOffset.Parse("2026-07-31T12:00:00Z").ToUnixTimeMilliseconds();
            var now = start;
            SegmentStreamWriter Writer(StreamSchema schema) => new(store.Root, schema, "fixture", clockUtcMs: () => now);
            string mac;
            using (var writer = Writer(DesktopSchema.For("macos")))
            {
                mac = writer.StreamId;
                writer.Run(r =>
                {
                    r.WriteState("window", "w", "set", now, null, Fields(("process", "p"), ("title", "One")));
                    r.WriteState("window", "other", "set", now, null, Fields(("title", "")));
                    return 0;
                });
                now += 1000;
                writer.Run(r => r.WriteState("window", "w", "set", now, null, null, unknownFields: ["title"]));
                now += 1000;
                writer.Run(r => r.WriteState("window", "w", "set", now, null, Fields(("title", "Two"))));
                now += 1000;
                writer.Run(r => r.WriteState("window", "other", "gone", now, null, null));
                // The next UTC month opens a second segment. Its baseline keeps each field's own observation time, so it takes two rows.
                now = start + 86_400_000;
                writer.Run(r => r.WriteState("window", "w", "set", now, null, Fields(("title", "Three"))));
            }
            using (var writer = Writer(CodexSchema.Schema))
                writer.Run(r =>
                {
                    for (var i = 0; i < 5; i++)
                        r.WriteEvent("item", now, Fields(("thread", "t"), ("kind", i < 4 ? "done" : "-start"), ("recorded_at", now - i * 1000),
                            ("content", i == 4 ? new string('x', 399) + "😀tail" : $$"""{"command":{{i}},"cwd":"/"}""")));
                    return 0;
                });

            // Edge only confirms Chrome's sample. The object outlives both runs.
            var observed = start;
            SegmentStreamWriter Browser(string name) => new(store.Root, XSchema.Schema, name, name, clockUtcMs: () => observed);
            using (var chrome = Browser("chrome"))
            {
                chrome.Run(r => r.WriteState("engagement", "a/p", "set", observed, null, Fields(("liked", 1L), ("requested_at", observed - 50))));
                // Two independent fields, with the earlier request delivered last.
                chrome.Run(r => r.WriteState("engagement", "a/order", "set", observed, null, Fields(("liked", 1L), ("requested_at", start - 10))));
                chrome.Run(r => r.WriteState("engagement", "a/order", "set", observed + 1, null, Fields(("bookmarked", 1L), ("requested_at", start - 30))));
                chrome.Run(r => r.WriteState("engagement", "a/gap", "set", observed, null, Fields(("liked", 1L))));
            }
            observed += 2000;
            long edgeRun;
            using (var edge = Browser("edge"))
            {
                edgeRun = edge.RunId;
                edge.Run(r => { r.ConfirmField("engagement", "a/p", "liked", observed - 100, observed); return 0; });
                edge.Run(r =>
                {
                    r.WriteState("engagement", "a/same", "set", start, null, Fields(("liked", 1L), ("bookmarked", 1L)));
                    r.ConfirmField("engagement", "a/same", "liked", null, observed);
                    r.ConfirmField("engagement", "a/same", "bookmarked", null, observed);
                    return 0;
                });
                observed = now;
                edge.Run(r => r.WriteState("engagement", "a/p", "set", observed, null, Fields(("bookmarked", 1L))));
                edge.Run(r => r.WriteState("engagement", "a/gap", "set", observed, null, Fields(("liked", 0L))));
                observed += 1000;
                edge.Run(r => { r.ConfirmField("engagement", "a/p", "liked", null, observed); return 0; });
                observed += 1000;
                edge.Run(r => r.WriteState("engagement", "a/p", "gone", observed, null, null));
                observed += 32 * 86_400_000L;
                edge.Run(r => r.WriteState("engagement", "a/gap", "set", observed, null, Fields(("bookmarked", 1L))));
                edge.Run(r => { r.ConfirmField("engagement", "a/same", "bookmarked", null, start + 2000); return 0; });
            }
            static string Instant(long t) => DateTimeOffset.FromUnixTimeMilliseconds(t).ToString("O");
            Task<JsonElement[]> Samples(long from, long to) => Lines("raw", "state", "x.engagement", "--key", "a/p", "--from", Instant(from), "--to", Instant(to));
            var liked = (await Samples(start + 2500, start + 2501)).Single(s => Text(s, "field") == "liked");
            Check(Text(liked, "observation") == "sampled" && !liked.TryGetProperty("from", out _) && !liked.TryGetProperty("to", out _) &&
                liked.GetProperty("at").GetInt64() == start && liked.GetProperty("requested_at").GetInt64() == start - 50 &&
                liked.GetProperty("value").GetInt32() == 1 && liked.GetProperty("confirmed_at").GetInt64() == start + 2000 &&
                liked.GetProperty("confirmed_requested_at").GetInt64() == start + 1900 &&
                liked.GetProperty("run").GetInt64() != edgeRun && liked.GetProperty("confirmed_run").GetInt64() == edgeRun, "sample survives reconnect");
            var confirmed = (await Lines("show", Text(liked, "ref")!)).Single().GetProperty("confirmed").GetProperty("liked");
            Check(confirmed.GetProperty("requested_at").GetInt64() == start + 1900 && confirmed.GetProperty("observed_at").GetInt64() == start + 2000 &&
                confirmed.GetProperty("confirmed_run").GetInt64() == edgeRun, "show opens the field's confirmation");
            Check(!(await Samples(start, start + 2000)).Single(s => Text(s, "field") == "liked").TryGetProperty("confirmed_at", out _), "exclusive confirmation bound");
            var carried = (await Samples(start, now + 1001)).Single(s => Text(s, "field") == "liked");
            Check(carried.GetProperty("last_known").GetBoolean() && carried.GetProperty("confirmed_at").GetInt64() == now + 1000 &&
                (await Lines("show", Text(carried, "ref")!)).Single().GetProperty("confirmed").GetProperty("liked").GetProperty("requested_at").ValueKind == JsonValueKind.Null,
                "carry updates a sample without duplicating it");
            Check((await Samples(now + 2000, now + 3000)).Length == 0, "gone discards last known fields");
            Check(!(await Samples(start, now + 3000)).Any(s => s.GetProperty("last_known").GetBoolean()), "gone retires previous samples");
            var removal = (await Lines("raw", "rows", "x.engagement", "--where=key=a/p", "--where=op=gone")).Single();
            Check(removal.GetProperty("row").GetProperty("at").GetInt64() == now + 2000 && Text(removal, "ref") != null,
                "the sampled object view can locate a disappearance even without any live fields");

            async Task<JsonElement[]> Requests() => (await Lines("raw", "state", "x.engagement", "--key", "a/order",
                "--from", Instant(start), "--to", Instant(observed + 1))).Where(row => Text(row, "field") == "requested_at").ToArray();
            RawQuery.StateReading[] SameTime() =>
                RawQuery.ReadState(store, "x.engagement", new(TimeZoneInfo.Utc, start, observed + 1), key: "a/same").ToArray();
            var same = SameTime();
            Check(same.Length == 2 && same.All(s => s.Confirmation?.ObservedAt == start + 2000) &&
                same.Single(s => s.Value.Field == "bookmarked").Stamp.Ref.Seq > same.Single(s => s.Value.Field == "liked").Stamp.Ref.Seq,
                "only a local confirmation moves the ref to its carry, even at the same time");
            var requests = await Requests();
            Check(requests.Length == 2 && requests.Single(r => r.GetProperty("last_known").GetBoolean()).GetProperty("value").GetInt64() == start - 30,
                "contiguous carries repeat the per-field request metadata without adding observations");

            using (var writer = Writer(BilibiliSchema.Schema))
                writer.Run(r =>
                {
                    r.WriteState("follow", "a/b", "set", start, null, Fields(("present", 1L), ("followed_at", start)));
                    return r.WriteState("follow", "a/b", "set", start + 1, null, unknownFields: ["present"], clearedFields: ["followed_at"]);
                });
            var missingFields = RawQuery.ReadState(store, "bilibili.follow", new(TimeZoneInfo.Utc, start + 2, now), key: "a/b")
                .ToDictionary(s => s.Value.Field, s => s.Value.Status);
            Check(missingFields["present"] == RawQuery.FieldStatus.Unknown && missingFields["followed_at"] == RawQuery.FieldStatus.Cleared,
                "sampled fields retain distinct unknown and cleared states");

            using (var browser = Writer(BrowserSchema.Schema))
                browser.Run(r =>
                {
                    for (var i = 0; i <= 1000; i++) r.WriteState("page", $"url/{i}", "set", start + i, null, Fields(("title", $"Page {i}")));
                    r.ConfirmField("page", "url/1", "title", null, start + 2000);
                    r.WriteState("page", "gone", "set", start, null, Fields(("title", "gone")));
                    return r.WriteState("page", "gone", "gone", start + 3000, null, null);
                });
            var recent = await Lines("raw", "state", "browser.page", "--from", Instant(start + 4000));
            Check(recent.Length == 1000 && Text(recent[0], "key") == "url/1" && Text(recent[1], "key") == "url/1000" &&
                recent[0].GetProperty("total").GetInt32() == 1001 && recent[0].GetProperty("truncated").GetBoolean(),
                "unkeyed samples are limited and ordered by last observation including confirmations, without gone objects");
            var onePage = (await Lines("raw", "state", "browser.page", "--from", Instant(start + 4000), "--limit", "1")).Single();
            Check(Text(onePage, "key") == "url/1" && onePage.GetProperty("truncated").GetBoolean(), "explicit sample limit");
            Check((await Lines("raw", "state", "browser.page", "--from", Instant(start + 4000), "--key", "url/0")).Length == 1,
                "a key outside the default limit remains directly accessible");

            var tables = await Lines("raw", "tables");
            var engagement = tables.Single(t => Text(t, "table") == "x.engagement");
            Check(Text(engagement, "observation") == "sampled" && Text(engagement, "identity_scope") == "account", "observation and scope");
            var window = tables.Single(t => Text(t, "table") == "macos.window");
            Check(Text(window, "shape") == "state" && window.GetProperty("has_reader").GetBoolean() &&
                Text(window.GetProperty("fields").EnumerateArray().Single(f => Text(f, "name") == "title"), "channel") == "window_title",
                "a table carries its own declaration");
            Check(Text(window.GetProperty("fields")[0], "description")?.Length > 0 &&
                Text(tables.Single(t => Text(t, "table") == "macos._runs"), "description")?.Length > 0,
                "descriptions for shared tables and envelope");
            var parts = window.GetProperty("parts").EnumerateArray().ToArray();
            Check(parts.Length == 2 && Text(parts[0], "month") == "2026-07" && parts[0].GetProperty("rows").GetInt64() == 5 &&
                parts[0].GetProperty("ops").GetProperty("gone").GetInt64() == 1 && parts[1].GetProperty("ops").GetProperty("carry").GetInt64() == 2,
                "rows and ops by segment");
            Check(parts[0].GetProperty("fields").GetProperty("title").EnumerateArray().Select(c => c.GetInt64()).SequenceEqual([3, 1, 1, 0]),
                "filled, empty, unknown and cleared are counted apart");
            Check(tables.Any(t => Text(t, "table") == "macos._runs" && Text(t, "shape") == "shared"), "shared tables are listed");

            var title = (await Lines("raw", "values", "macos.window", "--field", "title")).Single();
            Check(title.GetProperty("rows").GetInt64() == 8 && title.GetProperty("gone").GetInt64() == 1 && title.GetProperty("empty").GetInt64() == 1 &&
                title.GetProperty("distinct").GetInt64() == 4 && Text(title.GetProperty("top")[0], "value") == "Two", "values across segments");
            foreach (var (where, rows) in new[] { ("title=", 1), ("title~TWO", 2), ("title:unknown", 1), ("title:value", 4), ("unknown:null", 7), ("title:null", 1),
                ("process:null", 5), ("key=w", 6) })
                Check((await Lines("raw", "values", "macos.window", "--field", "seq", "--where=" + where)).Single().GetProperty("rows").GetInt64() == rows, where);

            var item = (await Lines("raw", "values", "codex.item")).ToDictionary(v => Text(v, "field")!);
            Check(item["content"].GetProperty("objects").GetInt64() == 4 && item["content"].GetProperty("keys").GetProperty("command").GetInt64() == 4,
                "top-level JSON keys");
            var lag = item["recorded_at"].GetProperty("lag_ms").EnumerateArray().Select(v => v.GetInt64()).ToArray();
            Check(lag.Length == 101 && lag[0] == 0 && lag[50] == 2000 && lag[100] == 4000, "percentiles of the delay behind the source's time");
            var longest = item["content"].GetProperty("top").EnumerateArray().Single(t => t.TryGetProperty("length", out _));
            Check(Text(longest, "value") == new string('x', 399) && longest.GetProperty("length").GetInt32() == 405, "cut text keeps whole characters");
            Check((await Lines("raw", "rows", "codex.item", "--where=content:length:405..405")).Single()
                .GetProperty("cut").GetProperty("content").GetInt32() == 405, "length uses the whole text before cutting");
            Check((await Lines("raw", "values", "codex.item", "--field", "kind", "--where=kind=-start")).Single().GetProperty("rows").GetInt64() == 1,
                "a value may start with a dash");

            var all = await Lines("raw", "rows", "codex.item");
            var paged = new List<string?>();
            for (string? after = null; ;)
            {
                var page = await Lines(["raw", "rows", "codex.item", "--limit", "2", .. after == null ? Array.Empty<string>() : ["--after", after]]);
                if (page.Length == 0) break;
                paged.AddRange(page.Select(r => Text(r, "ref")));
                after = Text(page[^1], "cursor");
            }
            Check(all.Length == 5 && paged.SequenceEqual(all.Select(r => Text(r, "ref"))), "paging through equal times neither repeats nor skips");
            var first = (await Lines("raw", "rows", "macos.window", "--where=title:unknown")).Single();
            Check(Text(first.GetProperty("row"), "unknown") == "title" && !first.GetProperty("row").TryGetProperty("title", out _) &&
                Text((await Lines("show", Text(first, "ref")!)).Single(), "kind") == "window", "a row is as written and its ref opens it");
            Check((await Lines("raw", "rows", "macos._runs")).All(r => !r.TryGetProperty("ref", out _)), "rows without an address have no ref");
            Check((await Lines("raw", "rows", "macos.window", "--from", "2026-08-01", "--time-zone", "UTC", "--where=op=set")).Length == 1, "time range");

            var life = await Lines("raw", "state", "macos.window", "--key", "w", "--from", "2026-07-01");
            var titles = life.Where(s => Text(s, "field") == "title").ToArray();
            Check(titles.Select(s => s.TryGetProperty("state", out var state) ? state.GetString() : Text(s, "value")).SequenceEqual(["One", "unknown", "Two"]) &&
                titles[0].GetProperty("from").GetInt64() == start && titles[0].GetProperty("to").GetInt64() == start + 1000, "folded values of one object");
            var at = DateTimeOffset.FromUnixTimeMilliseconds(start + 500).ToString("O");
            var moment = await Lines("raw", "state", "macos.window", "--from", at, "--to", DateTimeOffset.FromUnixTimeMilliseconds(start + 501).ToString("O"));
            Check(moment.Select(s => $"{Text(s, "key")}.{Text(s, "field")}={Text(s, "value")}").Order(StringComparer.Ordinal)
                .SequenceEqual(["other.title=", "w.process=p", "w.title=One"]), "every open object at one instant");

            // A segment written before the field existed neither fills it nor leaves it out.
            var older = VRChatSchema.Schema with
            {
                Kinds = [.. VRChatSchema.Schema.Kinds.Select(k => k.Name == "launch" ? k with { Fields = [.. k.Fields.Where(f => f.Name != "mode")] } : k)]
            };
            using (var writer = Writer(older)) writer.Run(r => r.WriteState("launch", "old", "set", now, null, Fields(("user_name", "u"))));
            var longKey = new string('k', 500);
            using (var writer = Writer(VRChatSchema.Schema))
                writer.Run(r => r.WriteState("launch", longKey, "set", now, null, Fields(("mode", "vr"))));
            var mode = (await Lines("raw", "values", "vrchat.launch", "--field", "mode")).Single();
            var written = (await Lines("raw", "rows", "vrchat.launch", "--where=mode:value")).Single();
            // The new segment holds its own row and the baseline of "old"; the older segment's row counts nowhere.
            Check(mode.GetProperty("rows").GetInt64() == 2 && (await Lines("raw", "rows", "vrchat.launch", "--where=mode:null")).Length == 1, "a missing column");
            Check(Text(written.GetProperty("row"), "key") == longKey, "an object's key is never cut");
            Check((await Lines("raw", "rows", "vrchat.launch", "--where=mode:length:..2")).Single().GetProperty("ref").ValueEquals(Text(written, "ref")),
                "a length range skips a missing column and a null baseline");

            const string zone = "America/New_York";
            const long ns = 1_800_000_000_000_000_000;
            var midnight = DateTimeOffset.Parse("2026-11-01T00:00:00-04:00").ToUnixTimeMilliseconds();
            var next = DateTimeOffset.Parse("2026-11-02T00:00:00-05:00").ToUnixTimeMilliseconds();
            var future = DateTimeOffset.Parse("2099-01-01T12:00:00Z").ToUnixTimeMilliseconds();
            using (var writer = Writer(new("facts", "sample",
                [new("item", ObservationKind.Event, IdentityScope.Device, false, "log", "", "samples", "",
                    [new("n", "INTEGER", ""), new("stamp", "INTEGER", "", "ns"), new("score", "REAL", ""),
                     new("label", "TEXT", ""), new("data", "BLOB", ""), new("expires", "INTEGER", "", "utc_ms")])])))
                writer.Run(r =>
                {
                    r.WriteEvent("item", midnight - 2, Fields());
                    r.WriteEvent("item", midnight - 1, Fields(("n", -5), ("stamp", ns), ("label", ""), ("data", Array.Empty<byte>()), ("expires", midnight - 1)));
                    r.WriteEvent("item", midnight, Fields(("n", -1), ("stamp", ns + 1), ("score", -0.5), ("label", "😀"), ("data", new byte[2]), ("expires", midnight)));
                    r.WriteEvent("item", next - 1, Fields(("n", 0), ("stamp", ns + 2), ("score", 0.25), ("label", "a\0b"), ("data", new byte[3]), ("expires", next - 1)));
                    r.WriteEvent("item", next, Fields(("n", 4), ("score", 0.5), ("label", "four"), ("data", new byte[4]), ("expires", future)));
                    return 0;
                });

            var sample = (await Lines("raw", "values", "sample.item", "--time-zone", zone)).ToDictionary(v => Text(v, "field")!);
            var stamps = sample["stamp"].GetProperty("percentiles");
            var lengths = sample["label"].GetProperty("lengths");
            var sizes = sample["data"].GetProperty("sizes");
            Check(stamps[50].GetInt64() == ns + 1 && stamps[100].GetInt64() == ns + 2, "integer percentiles retain nanoseconds");
            Check(lengths[0].GetInt32() == 2 && lengths[50].GetInt32() == 3, "UTF-16 lengths include embedded NULs");
            foreach (var (where, expected) in new (string, int[])[]
            {
                ("n:-5..-1", [-1, -5]), ("n:-1..", [4, 0, -1]), ("n:..0", [0, -1, -5]), ("n:-1.5..-0.5", [-1]),
                ($"stamp:{stamps[50]}..{stamps[100]}", [0, -1]), ("score:-0.5..0.25", [0, -1]),
                ($"label:length:{lengths[0]}..{lengths[50]}", [0, -1]), ("label:length:0..0", [-5]), ("label:length:3..", [4, 0]),
                ($"data:length:{sizes[50]}..{sizes[75]}", [0, -1]), ("data:length:..0", [-5]),
                ("at:2026-11-01T00:00-04:00..2026-11-02T05:00:00Z", [0, -1]),
                ("at:2026-11-01T03:59:59.9999Z..2026-11-01T04:00:00.0001Z", [-1]),
                ("expires:2099-01-01..2099-01-01", [4]), ("expires:2099-01-01T12:00Z..", [4]), ("expires:..2026-11-01", [0, -1, -5])
            })
                Check((await Lines("raw", "rows", "sample.item", "--time-zone", zone, "--where=" + where))
                    .Select(r => r.GetProperty("row").GetProperty("n").GetInt32()).SequenceEqual(expected), where);
            foreach (var field in new[] { "at", "expires" })
            {
                var count = sample[field].GetProperty("days").GetProperty("2026-11-01").GetInt32();
                Check(count == 2 && (await Lines("raw", "rows", "sample.item", "--time-zone", zone, $"--where={field}:2026-11-01..2026-11-01")).Length == count,
                    $"days and ranges agree on a 25-hour day for {field}");
            }
            var combined = (await Lines("raw", "values", "sample.item", "--field=n", "--where=label:value", "--where=n:..0",
                "--where=label:length:3..", "--where=data:length:..3")).Single();
            Check(combined.GetProperty("rows").GetInt32() == 1 && combined.GetProperty("top")[0].GetProperty("value").GetInt32() == 0, "combined conditions");

            // Without the segment between them, a later baseline takes effect after its row was observed.
            using (var writer = Writer(DesktopSchema.For("windows")))
            {
                writer.Run(r => r.WriteState("process", "p", "set", now, null, Fields(("app_name", "A"))));
                for (var i = 0; i < 2; i++)
                {
                    now += 32 * 86_400_000L;
                    writer.Run(r => r.WriteState("process", "q" + i, "set", now, null, Fields(("app_name", "Q"))));
                }
                now += 1000;
                writer.Run(r => r.WriteCoverage("applications", "run", now, now, "tick"));
            }
            var gap = Directory.EnumerateFiles(temp.FullName, "000002-*.sqlite", SearchOption.AllDirectories).Single(f => f.Contains("windows"));
            Store.SetReadOnly(gap, false);
            File.Delete(gap);
            var span = (await Lines("raw", "state", "windows.process", "--key", "p", "--from", "2026-09-01")).Where(s => Text(s, "field") == "app_name").ToArray();
            Check(span.Length > 0 && span[0].GetProperty("from").GetInt64() > span[0].GetProperty("at").GetInt64(), "the baseline takes effect after the gap");
            var baseline = RawQuery.ReadState(store, "windows.process", new(TimeZoneInfo.Utc, 0, now), key: "p")
                .Last(s => s.Value.Field == "app_name");
            Check(baseline.Stamp!.At < baseline.Stamp.EffectiveAt && baseline.Stamp.EffectiveAt == baseline.Start,
                "a missing segment separates the observation and baseline times");
            foreach (var s in span)
                Check(s.GetProperty("at").GetInt64() == (await Lines("show", Text(s, "ref")!)).Single().GetProperty("row").GetProperty("at").GetInt64(),
                    "at is the time on the row that ref opens");
            var prefix = Directory.EnumerateFiles(temp.FullName, "000001-*.sqlite", SearchOption.AllDirectories).Single(f => f.Contains("windows"));
            Store.SetReadOnly(prefix, false);
            File.Delete(prefix);
            var missing = InventoryQuery.Read(store).SelectMany(d => d.Sources).Single(s => s.Source == "windows").Missing;
            Check(missing.Length == 2 && missing[0].EndsWith("/segment 000001") && missing[1].EndsWith("/segment 000002"), "only segment 3 is present");
            var xFiles = store.LatestSegments("facts", "x", store.FactStreams("x").Single());
            var moved = Path.Combine(temp.FullName, "middle.sqlite");
            Store.SetReadOnly(xFiles[1].Path, false);
            File.Move(xFiles[1].Path, moved);
            var afterGap = RawQuery.ReadState(store, "x.engagement", new(TimeZoneInfo.Utc, observed, observed + 1), key: "a/gap");
            Check(afterGap.Single(s => s.Value.Field == "liked").Value.Value is 0L, "a new carry value after a gap replaces stale evidence");
            Check(SameTime().Select(s => s.Stamp.Ref).SequenceEqual(same.Select(s => s.Stamp.Ref)),
                "a gap retains a new confirmation even when the previous copy had the same timestamp");
            File.Move(moved, xFiles[1].Path);
            Store.SetReadOnly(xFiles[0].Path, false);
            File.Delete(xFiles[0].Path);
            var currentRequest = (await Requests()).Single(r => r.GetProperty("last_known").GetBoolean());
            Check(currentRequest.GetProperty("value").GetInt64() == start - 30, "a prefix carry restores requested_at by write order");
            var latest = carried.GetProperty("confirmed_at").GetInt64();
            Check((await Samples(latest, latest + 1)).Single(s => Text(s, "field") == "liked").GetProperty("confirmed_at").GetInt64() == latest,
                "carry alone restores a sample with its confirmation");

            var device = Text(parts[0], "device")!;
            Check((await Lines("raw", "rows", "macos.window", "--device", device)).Length == 8, "one device");
            foreach (var (message, invalid) in new (string, string[])[]
            {
                ("--limit", ["raw", "state", "browser.page", "--limit", "0"]),
                ("没有这张表", ["raw", "rows", "macos.nothing"]), ("表名写成", ["raw", "rows", "window"]), ("只有状态表", ["raw", "state", "codex.item"]),
                ("只有状态表", ["raw", "state", "macos._runs", "--from", "2026-07-01"]), ("没有这台设备", ["raw", "rows", "macos.window", "--device", "x"]),
                ("--where", ["raw", "rows", "macos.window", "--where=title"]), ("状态只有", ["raw", "rows", "macos.window", "--where=title:gone"]),
                ("length:A..B", ["raw", "rows", "sample.item", "--where=label:other"]),
                ("数值", ["raw", "rows", "sample.item", "--where=n:length:1..2"]),
                ("label:length:A..B", ["raw", "values", "sample.item", "--where=label:1..2"]),
                ("data:length:A..B", ["raw", "rows", "sample.item", "--where=data:..2"]),
                ("不能大于", ["raw", "rows", "sample.item", "--where=stamp:1800000000000000001..1800000000000000000"]),
                ("不能大于", ["raw", "rows", "sample.item", "--where=label:length:3..2"]),
                ("不能晚于", ["raw", "values", "sample.item", "--where=expires:2026-11-02..2026-11-01"]),
                ("数字", ["raw", "rows", "sample.item", "--where=score:x..1"]),
                ("数字", ["raw", "rows", "sample.item", "--where=data:length:..NaN"]),
                ("YYYY-MM-DD", ["raw", "rows", "sample.item", "--where=at:..2026-11-01T00:00"]),
                ("至少", ["raw", "rows", "sample.item", "--where=n:.."]),
                ("至少", ["raw", "values", "sample.item", "--where=label:length:.."]),
                ("没有这个字段", ["raw", "rows", "sample.item", "--where=missing:1..2"]),
                ("没有这个字段", ["raw", "values", "macos.window", "--field", "nothing"]), ("cursor", ["raw", "rows", "macos.window", "--after", "1"]),
                ("没有这个字段", ["raw", "rows", "macos.window", "--where=nothing=1"]), ("没有时间列", ["raw", "rows", "macos._progress", "--from", "2026-07-01"])
            })
                try { await Lines(invalid); throw new Exception("accepted: " + string.Join(' ', invalid)); }
                catch (ArgumentException error) { Check(error.Message.Contains(message), error.Message); }

            SegmentStreamWriter Connect() => new(store.Root, BrowserSchema.Schema, "fixture",
                configJson: """{"browser":"chrome","profileId":"p"}""", clockUtcMs: () => now);
            foreach (var table in new[] { "bookmark", "download" })
            {
                var initial = now;
                const string key = "chrome/p/1";
                long? Snapshot(SegmentRound round) => round.ReconcileSnapshot(table, table + "s", now,
                    new Dictionary<string, SnapshotState> { [key] = new(Fields(("url", "original"))) },
                    keyInScope: k => k.StartsWith("chrome/p/", StringComparison.Ordinal), reuseAcrossRuns: true);
                using (var writer = Connect())
                {
                    writer.Run(Snapshot);
                    foreach (var other in new[] { "edge/p/1", "chrome/q/1" })
                        writer.Run(r => r.WriteState(table, other, "set", now, null, Fields(("url", "other"))));
                    now += 1000;
                }
                now += table == "download" ? 32 * 86_400_000L : 1000;
                using var reconnected = Connect();
                now += 1000;
                Check(reconnected.Run(Snapshot) == null, "the reconnect snapshot has no changed rows");
                var complete = now;
                now += 1000;
                reconnected.Run(r => r.WriteState(table, key, "set", now, null, Fields(("url", "changed"))));
                now += 1000;
                reconnected.Run(r => r.WriteCoverage(table + "s", "snapshot", now, now, "complete"));
                var spans = RawQuery.ReadState(store, "browser." + table, new(TimeZoneInfo.Utc, initial, now), key: key).ToArray();
                Check(spans.Length == 3 && spans[0].End == initial + 1000 && spans[1].Start == complete &&
                    spans[1].End == complete + 1000 && spans[1].Stamp.Ref == spans[0].Stamp.Ref &&
                    spans[1].Value.Entity.Run == reconnected.RunId && spans[2].Value.Value is "changed",
                    table + " restores unchanged fields from snapshot completion until the next patch, leaving the disconnect empty");
                var restored = (await Lines("raw", "state", "browser." + table, "--from", Instant(complete + 1),
                    "--to", Instant(complete + 2))).Single();
                Check(Text(restored, "key") == key && Text(restored, "value") == "original" &&
                    restored.GetProperty("at").GetInt64() == initial, table + " only recovers the confirming browser and profile");
            }

            StreamSchema Metric(string unit, string type, ObservationKind observation = ObservationKind.Sampled) => new("facts", "metric",
                [new("reading", observation, IdentityScope.Device, true, "mixed", "id", "fixture", "",
                    [new("duration", "INTEGER", "", unit), new("score", type, ""), new("name", "TEXT", "")])]);
            var measurement = now;
            using (var writer = Writer(Metric("ms", "INTEGER")))
            {
                writer.Run(r => r.WriteState("reading", "a", "set", now, null, Fields(("duration", 123L), ("score", 1L), ("name", "one"))));
                writer.Run(r => r.WriteState("reading", "c", "set", now + 1, null, Fields(("duration", 1L))));
            }
            now += 1000;
            using (var writer = Writer(Metric("s", "REAL")))
                writer.Run(r => r.WriteState("reading", "b", "set", now, null, Fields(("duration", 42L), ("score", 0.5))));
            var metrics = await Lines("raw", "state", "metric.reading", "--from", Instant(measurement), "--to", Instant(now + 1));
            var oldDuration = metrics.Single(r => Text(r, "field") == "duration" && Text(r, "key") == "a");
            Check(!oldDuration.GetProperty("last_known").GetBoolean() && oldDuration.GetProperty("value").GetInt64() == 123 &&
                Text(oldDuration, "unit") == "ms", "a change of units retires the sample under its original declaration");
            var scores = metrics.Where(r => Text(r, "field") == "score").ToDictionary(r => Text(r, "key")!);
            Check(!scores["a"].GetProperty("last_known").GetBoolean() && Text(scores["a"], "type") == "INTEGER" &&
                scores["b"].GetProperty("last_known").GetBoolean() && Text(scores["b"], "type") == "REAL",
                "a type change preserves both declarations");
            Check(RawQuery.ReadState(store, "metric.reading", new(TimeZoneInfo.Utc, now, now + 1), key: "a")
                .Single().Value.Field == "name", "only compatible sampled fields remain known under the new declaration");
            Check(RawQuery.ReadState(store, "metric.reading", new(TimeZoneInfo.Utc, measurement, now), key: "a")
                .Single(s => s.Value.Field == "duration").LastKnown, "a later schema change cannot affect an earlier query");
            var ranked = RawQuery.ReadState(store, "metric.reading", new(TimeZoneInfo.Utc, now, now + 1), limit: 2).ToArray();
            Check(ranked.Select(s => s.Value.Entity.Key).Distinct().SequenceEqual(["b", "a"]) && ranked.All(s => s.Total == 2),
                "a key with only retired fields does not displace a current sample");

            now += 1000;
            var changed = now;
            using (var writer = Writer(Metric("s", "REAL", ObservationKind.Continuous)))
            {
                writer.Run(r => r.WriteState("reading", "live", "set", now, null, Fields(("name", "continuous"))));
                now += 1000;
            }
            var continuous = new QueryRange(TimeZoneInfo.Utc, changed, now);
            Check(!RawQuery.ReadState(store, "metric.reading", continuous, key: "a").Any(),
                "a continuous declaration retires a keyed sample even without a replacement row");
            Check(RawQuery.ReadState(store, "metric.reading", continuous).Single() is { Start: not null, Value.Value: "continuous" },
                "retired samples no longer rank alongside continuous values");
            bool[] LastKnown(long until) => RawQuery.ReadState(store, "metric.reading", new(TimeZoneInfo.Utc, measurement, until), key: "b")
                .Select(r => r.LastKnown).ToArray();
            Check(LastKnown(changed) is [true, true] && LastKnown(now) is [false, false],
                "the observation change only retires samples once it falls inside the range");
            using (var writer = Writer(Metric("s", "REAL")))
                writer.Run(r => r.WriteState("reading", "new", "set", now, null, Fields(("name", "sample"))));
            Check(RawQuery.ReadState(store, "metric.reading", new(TimeZoneInfo.Utc, now, now + 1), limit: 1)
                .Single() is { Value.Entity.Key: "new", Total: 1, Truncated: false },
                "sampling again does not restore retired objects to the ranking");

            Console.WriteLine("PASS: raw tables, value counts, conditions, paging and folded state");

            async Task<JsonElement[]> Lines(params string[] args)
            {
                using var output = new StringWriter();
                Check(await Commands.Create(null, output).Parse(["--store", store.Root, .. args])
                    .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0, "failed: " + string.Join(' ', args));
                return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
                {
                    using var doc = JsonDocument.Parse(line);
                    return doc.RootElement.Clone();
                }).ToArray();
            }
        }
        finally { DeleteFixture(temp); }

        static Dictionary<string, object?> Fields(params (string Key, object? Value)[] fields) => fields.ToDictionary(p => p.Key, p => p.Value);
        static string? Text(JsonElement row, string key) => row.GetProperty(key).GetString();
    }
}
