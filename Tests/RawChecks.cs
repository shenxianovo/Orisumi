#:project ../Host/Cli/Orisumi.Cli.csproj
#:property AssemblyName=RawChecks
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=false

using System.CommandLine;
using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Query;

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

    var tables = await Lines("raw", "tables");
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
        [new("item", KindShape.Event, 1, false, "log", "", "samples", "",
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

    var device = Text(parts[0], "device")!;
    Check((await Lines("raw", "rows", "macos.window", "--device", device)).Length == 8, "one device");
    foreach (var (message, invalid) in new (string, string[])[]
    {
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
finally
{
    foreach (var file in temp.EnumerateFiles("*.sqlite", SearchOption.AllDirectories))
        if (file.IsReadOnly) Store.SetReadOnly(file.FullName, false);
    temp.Delete(true);
}

static Dictionary<string, object?> Fields(params (string Key, object? Value)[] fields) => fields.ToDictionary(p => p.Key, p => p.Value);
static string? Text(JsonElement row, string key) => row.GetProperty(key).GetString();
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
