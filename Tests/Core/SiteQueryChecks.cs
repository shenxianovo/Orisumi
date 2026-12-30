using System.CommandLine;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Query;

internal sealed partial class SiteQueryChecks(DirectoryInfo temp)
{
    private Store store = new(temp.FullName);
    private static readonly long start = DateTimeOffset.Parse("2026-07-02T00:00:00+09:00").ToUnixTimeMilliseconds();
    private const long day = 86_400_000;
    private static readonly QueryRange range = new(TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo"), start, start + 2 * day);
    private const string config = """{"browser":"chrome","profileId":"p"}""";
    private const string xUrl = "https://x.com/me/likes", biliUrl = "https://www.bilibili.com/history";

    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-sites-");
        try
        {
            var sites = new SiteQueryChecks(temp);
            await sites.BilibiliActions();
            var postRef = sites.WriteX();
            var bili = sites.WriteBilibili();
            await sites.CheckEvents(postRef, bili);
            await sites.XLists();
            sites.BilibiliMemberships();
            await sites.XSnapshots();
            Console.WriteLine("PASS: X and Bilibili account events, cross-device merge, overview and sync filtering");
        }
        finally { temp.Delete(true); }
    }

    private async Task CheckEvents(string postRef, BilibiliRefs bili)
    {
        Write(BrowserSchema.Schema, (r, _) =>
        {
            void CollectorTab(string key, string url)
            {
                r.WriteEvent("collector_tab", start, Fields(("tab", key)));
                Set(r, 0, "tab", key, ("url", url));
                r.WriteState("tab", key, "gone", start + 30, null);
            }
            CollectorTab("p/b/t/1", xUrl);
            CollectorTab("p/b/t/2", biliUrl);
            foreach (var (id, at, url) in new[] { ("1", 10, xUrl), ("2", 20, biliUrl), ("3", 1_031, xUrl) })
                r.WriteEvent("visit", start + 1_050, Fields(("browser", "chrome"), ("profile_id", "p"), ("visit_id", id), ("url", url),
                    ("visited_at", start + at), ("is_local", 1), ("transition", "link")));
        });

        var events = EventQuery.Read(store, range, ["x", "bilibili"], [], null).OrderBy(e => e.At).ToArray();
        await CheckX(events, postRef);
        CheckBilibili(events, bili);
        Check(events.All(e => !e.Kind.Contains('_') && e.Kind is not ("action" or "sync" or "media" or "tweet" or "user")),
            "only derived events by default: " + string.Join(",", events.Select(e => e.Kind).Distinct()));
        var rawKinds = EventQuery.Read(store, range, ["x"], ["action", "tweet"], null).Select(e => e.Kind).ToArray();
        Check(rawKinds.SequenceEqual(["action", "action", "action"]), "opt-in generic tables: " + string.Join(",", rawKinds));
        Check(EventQuery.Read(store, range, ["browser"], [], null).Single().At == start + 1_031, "browser-only excludes collector visits");

        var syncs = EventQuery.Read(store, range with { To = start + 2 }, ["x", "bilibili"], ["sync"], null).ToArray();
        Check(syncs.Select(e => (e.Source, e.At)).SequenceEqual([("x", start), ("bilibili", start + 1)]) &&
            syncs.All(e => (string?)e.Data["ended_at"] == range.Format(start + 30)),
            "both site syncs use their start time even when the end is out of range");

        using var output = new StringWriter();
        Check(await Commands.Create(null, output).Parse(["--store", store.Root, "overview", "--from", "2026-07-02", "--to", "2026-07-03",
            "--time-zone", "Asia/Tokyo"]).InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0, "overview");
        var rows = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonElement.Parse(line)).ToArray();
        using var detail = new StringWriter();
        Check(await Commands.Create(null, detail).Parse(["--store", store.Root, "day", "--date", "2026-07-02", "--time-zone", "Asia/Tokyo"])
            .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0, "day");
        var report = JsonElement.Parse(detail.ToString());
        var devices = report.GetProperty("devices").EnumerateArray()
            .ToDictionary(d => d.GetProperty("device").GetString()!);
        Check(devices.Values.Single(d => d.GetProperty("this_host").GetBoolean())
            .GetProperty("rows").GetProperty("browser").GetProperty("collector_tab").GetInt32() == 2,
            "count collector markers alongside the derived visits");
        Check(devices.Values.All(d => !d.TryGetProperty("activities", out var activities) || !activities.TryGetProperty("bilibili", out var b) ||
            !b.TryGetProperty("watch", out _)), "shared watches are excluded from device counts");
        Check(devices.Values.All(d => !d.TryGetProperty("rows", out var tables) || tables.EnumerateObject()
            .All(source => source.Value.EnumerateObject().All(t => !t.Name.Contains('.') && t.Name is not ("playback" or "action"))))
            && report.GetProperty("accounts").EnumerateArray().All(a => !a.TryGetProperty("rows", out _)),
            "activities are excluded from generic table counts");
        foreach (var group in events.GroupBy(e => (e.Device, e.Source, e.Kind, Date: range.Format(e.At)[..10],
            Account: e.Device == null ? e.Data["account"]!.ToString() : null)))
        {
            var (device, source, kind, date, account) = group.Key;
            JsonElement Counts(JsonElement row) => device != null ? row.GetProperty("activities").GetProperty(source) :
                row.GetProperty("accounts").EnumerateArray().Single(a => a.GetProperty("source").GetString() == source &&
                    a.GetProperty("account").GetString() == account).GetProperty("activities");
            var counts = Counts(rows.Single(d => d.GetProperty("date").GetString() == date && d.GetProperty("device").GetString() == device));
            Check(counts.GetProperty(kind).GetInt32() == group.Count() && !counts.EnumerateObject().Any(p => p.Name.StartsWith("tweet.") ||
                p.Name.StartsWith("history_item.")), "overview " + kind);
            if (date == "2026-07-02")
                Check(Counts(device == null ? report : devices[device]).GetProperty(kind).GetInt32() == group.Count(), "day " + kind);
        }
    }

    private static Dictionary<string, object?> Fields(params (string Key, object? Value)[] fields) => fields.ToDictionary(p => p.Key, p => p.Value);
    private void Write(StreamSchema schema, Action<SegmentRound, string> write, bool peer = false)
    {
        if (peer) File.Delete(store.SegmentPointerFile("facts", schema.Source));
        string path;
        using (var writer = new SegmentStreamWriter(store.Root, schema, "fixture", configJson: config, clockUtcMs: () => start))
        {
            writer.Run(r => { write(r, writer.StreamId); return 0; });
            path = writer.CurrentPath;
        }
        if (!peer) return;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE _segment SET platform='windows',hardware_uuid='peer',machine_guid='peer';
            UPDATE _runs SET host_json='{"hostName":"peer"}'
            """;
        cmd.ExecuteNonQuery();
    }

    private long Set(SegmentRound r, int t, string kind, string key, params (string, object?)[] fields) =>
        r.WriteState(kind, key, "set", start + t, null, Fields(fields));

    private static void Sync(SegmentRound r, long startedAt) =>
        r.WriteEvent("sync", start + 30, Fields(("sync_id", Guid.NewGuid().ToString()), ("trigger", "alarm"),
            ("started_at", startedAt), ("ended_at", start + 30), ("result", "empty")));

    private async Task<JsonElement[]> Cli(params string[] args)
    {
        using var lines = new StringWriter();
        Check(await Commands.Parse(Commands.Create(null, lines), ["--store", store.Root, ..args])
            .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0, $"CLI {args[0]}");
        return lines.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonElement.Parse(l)).ToArray();
    }
}
