#:project ../Host/Cli/Orisumi.Cli.csproj
#:property AssemblyName=SiteQueryChecks
#:property PublishAot=false

using System.CommandLine;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Query;

static void Check(bool ok, string name) { if (!ok) throw new Exception(name); }
static Dictionary<string, object?> Fields(params (string Key, object? Value)[] fields) => fields.ToDictionary(p => p.Key, p => p.Value);
var temp = Directory.CreateTempSubdirectory("orisumi-sites-");
try
{
    var store = new Store(temp.FullName);
    var start = DateTimeOffset.Parse("2026-07-02T00:00:00+09:00").ToUnixTimeMilliseconds();
    const long day = 86_400_000;
    var range = new QueryRange(TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo"), start, start + 2 * day);
    const string config = """{"browser":"chrome","profileId":"p"}""";
    void Write(StreamSchema schema, Action<SegmentRound, string> write, bool peer = false)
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
    long Set(SegmentRound r, int t, string kind, string key, params (string, object?)[] fields) =>
        r.WriteState(kind, key, "set", start + t, null, Fields(fields));
    void List(SegmentRound r, int t, string ids, int first = 1, string list = "likes") => r.WriteEvent("list_read", start + t,
        Fields(("account", "1"), ("list", list), ("first_page", first), ("post_ids", ids)));
    void Sync(SegmentRound r, string url) => r.WriteEvent("sync", start + 30, Fields(("sync_id", "s"), ("trigger", "alarm"),
        ("browser_session", "b"), ("started_at", start), ("ended_at", start + 30), ("urls_json", $"""["{url}"]"""), ("result", "empty")));
    const string xUrl = "https://x.com/me/likes", biliUrl = "https://www.bilibili.com/history";
    var beforeSix = start + 350 * 60_000;
    var afterSix = start + 370 * 60_000;
    var observed = afterSix + 600_000;
    string postRef = "", watchRef = "", tripleRef = "";
    Write(XSchema.Schema, (r, stream) =>
    {
        List(r, -30, """["10","11"]""");
        List(r, -20, """["12"]""", 0);
        Set(r, -10, "engagement", "1/21", ("account", "1"), ("post_id", "21"), ("liked", 0));
        List(r, 1, """["10","11","12","13"]""");
        Set(r, 2, "engagement", "1/20", ("account", "1"), ("post_id", "20"), ("liked", 1));
        // The collector can deliver the list a millisecond after its engagement flags.
        List(r, 3, """["20","10","14"]""");
        Set(r, 4, "engagement", "1/21", ("liked", 1));
        Set(r, 4, "engagement", "1/22", ("account", "1"), ("post_id", "22"), ("liked", 1));
        r.WriteEvent("action", start + 5, Fields(("account", "1"), ("action", "like"), ("post_id", "23"), ("started_at", start + 4)));
        Set(r, 5, "engagement", "1/23", ("account", "1"), ("post_id", "23"), ("liked", 1), ("bookmarked", 0));
        Set(r, 6, "engagement", "1/23", ("liked", 0));
        Set(r, 7, "engagement", "1/23", ("liked", 1), ("bookmarked", 1));
        long Tweet(string id, string body, string? field = null) => Set(r, 10, "tweet", id, ("post_id", id),
            ("author_id", "1"), ("created_at", start + 8), ("text", body), ("client", "web"), (field ?? "lang", field == null ? "en" : "20"));
        var seq = Tweet("30", "A &amp; B https://t.co/a https://t.co/b");
        postRef = $"x/{stream}/{seq}";
        Set(r, 11, "tweet", "30", ("urls_json", """["https://example.org/"]"""));
        Tweet("31", "@other @more reply", "in_reply_to_id");
        Tweet("32", "https://t.co/c", "quoted_id");
        Tweet("33", "RT @other: short", "retweet_of_id");
        Set(r, 12, "inbox_message", "1/40", ("account", "1"), ("post_id", "40"), ("kind", "reply"));
        Set(r, 12, "post_reaction", "1/30/like/2", ("account", "1"), ("post_id", "30"), ("user_id", "2"), ("kind", "like"), ("read_at", start));
        Set(r, 12, "post_reaction", "1/30/like/1", ("account", "1"), ("post_id", "30"), ("user_id", "1"), ("kind", "like"));
        Set(r, 12, "follow", "2/1", ("follower_id", "2"), ("followed_id", "1"), ("read_at", start));
        // A list opened before the peer's unfollow arrives after the peer's confirmation.
        r.WriteEvent("people_read", start + 30, Fields(("account", "1"), ("list", "following"), ("first_page", 1),
            ("user_ids", """["2","5"]"""), ("started_at", start + 10)));
        foreach (var user in new[] { "2", "5" })
            Set(r, 30, "follow", "1/" + user, ("follower_id", "1"), ("followed_id", user), ("present", 1), ("started_at", start + 10));
        // Same-millisecond reversal omits unchanged started_at in the sparse row; folding preserves start+10.
        Set(r, 31, "follow", "1/6", ("follower_id", "1"), ("followed_id", "6"), ("present", 1), ("started_at", start + 10));
        Set(r, 35, "follow", "1/6", ("present", 0));
        Set(r, 12, "post_metrics", "30", ("post_id", "30"), ("like_count", 2), ("reply_count", 0), ("read_at", start),
            ("non_public_json", """{"clicks":4}"""), ("organic_json", """{"views":9}"""));
        // Two devices page through the same list at once.
        List(r, -40, """["90"]""", list: "bookmarks");
        List(r, 50, """["91","92"]""", list: "bookmarks");
        List(r, 52, """["93","90"]""", 0, "bookmarks");
        Sync(r, xUrl);
    });
    Write(XSchema.Schema, (r, _) =>
    {
        List(r, 13, """["20","10"]""");
        List(r, 51, """["91","92","93","90"]""", list: "bookmarks");
        Set(r, 14, "engagement", "1/21", ("account", "1"), ("post_id", "21"), ("liked", 1));
        Set(r, 15, "tweet", "30", ("post_id", "30"), ("author_id", "1"), ("created_at", start + 8));
        Set(r, 16, "user", "2", ("user_id", "2"), ("handle", "other"), ("name", "Other"));
        Set(r, 17, "tweet", "20", ("post_id", "20"), ("author_id", "2"), ("text", "Long &lt;body&gt;"), ("text_complete", 1));
        Set(r, 18, "tweet", "40", ("post_id", "40"), ("created_at", start + 9), ("author_id", "2"), ("text", "@me hi"), ("in_reply_to_id", "30"));
        // A second device only saw the mention, without the reply context.
        Set(r, 19, "inbox_message", "1/40", ("account", "1"), ("post_id", "40"), ("kind", "mention"));
        Set(r, 20, "post_metrics", "30", ("post_id", "30"), ("like_count", 3));
        Set(r, 21, "post_reaction", "1/30/like/2", ("account", "1"), ("post_id", "30"), ("user_id", "2"), ("kind", "like"));
        Set(r, 21, "follow", "1/2", ("present", 0), ("started_at", start + 20));
        r.WriteEvent("action", start + 21, Fields(("account","1"), ("user_id","2"), ("action","unfollow"), ("started_at", start + 20)));
        Set(r, 22, "follow", "1/3", ("present", 0));
        r.WriteEvent("action", start + 24, Fields(("account","1"), ("user_id","3"), ("action","follow"), ("started_at", start + 23)));
        Set(r, 22, "follow", "1/4", ("present", 0));
        r.WriteEvent("people_read", start + 25, Fields(("account","1"), ("list","following"), ("first_page",1), ("user_ids","[\"4\"]"), ("started_at", start + 23)));
        r.WriteEvent("people_read", start + 26, Fields(("account","1"), ("list","following"), ("first_page",1), ("user_ids","[\"2\"]"), ("started_at", start + 19)));
        Set(r, 27, "follow", "1/6", ("follower_id", "1"), ("followed_id", "6"), ("present", 1), ("started_at", start + 20));
    }, peer: true);
    Write(BilibiliSchema.Schema, (r, stream) =>
    {
        const string key = "1/archive:7";
        void Likes(int t, int first, string ids) => r.WriteEvent("list_read", start + t,
            Fields(("account", "1"), ("list", "likes"), ("first_page", first), ("keys_json", ids)));
        Likes(-1, 1, """["av:1"]""");
        Likes(1, 1, """["av:3"]""");
        Likes(2, 0, """["av:2","av:1","av:4"]""");
        var triple = r.WriteEvent("action", start + 4, Fields(("action", "triple"), ("account", "1"), ("media_key", "av:7"), ("coins", 2)));
        tripleRef = $"bilibili/{stream}/{triple}";
        Set(r, 24, "engagement", "1/av:7", ("account", "1"), ("media_key", "av:7"), ("coined_at", start + 3), ("coins", 2));
        Set(r, 25, "folder", "1/8", ("account", "1"), ("folder_id", "8"), ("name", "Music"));
        Set(r, 26, "folder_item", "1/8/av:7", ("account", "1"), ("folder_id", "8"), ("media_key", "av:7"), ("favorited_at", start + 3), ("present", 1));
        r.WriteState("folder_item", "1/8/av:7", "set", start + 27, null, Fields(("present", 0)), clearedFields: ["favorited_at"]);
        r.WriteEvent("action", start + 28, Fields(("action", "favorite"), ("account", "1"), ("media_key", "av:7"), ("folder_id", "8")));
        r.WriteEvent("action", start + 29, Fields(("action", "coin"), ("account", "1"), ("media_key", "ep:3"), ("coins", 1)));
        Set(r, 30, "comment", "9", ("rpid", "9"), ("media_key", "av:7"), ("author_id", "1"), ("text", "ok"), ("created_at", start + 5), ("parent_id", "10"));
        Set(r, 31, "comment", "10", ("rpid", "10"), ("author_id", "2"), ("text", "parent"), ("created_at", start + 4));
        Set(r, 32, "inbox_message", "1/at/11", ("account", "1"), ("kind", "at"), ("message_id", "11"), ("media_key", "cv:1"),
            ("sender_id", "2"), ("happened_at", start + 6), ("source_text", "hello"));
        // Added again today, but the first list read afterwards only has the folder it has been in for months.
        r.WriteEvent("action", start + 33, Fields(("action", "favorite"), ("account", "1"), ("media_key", "av:50")));
        Set(r, 34, "folder_item", "1/8/av:50", ("account", "1"), ("folder_id", "8"), ("media_key", "av:50"), ("favorited_at", start - 90 * day), ("present", 1));
        Sync(r, biliUrl);
        r.WriteState("history_item", key, "set", beforeSix, null, Fields(("account", "1"), ("business", "archive"),
            ("media_key", "av:7"), ("page", 2), ("viewed_at", beforeSix), ("progress_ms", 100), ("device_type", 5), ("finished", 0)));
        var seq = r.WriteState("history_item", key, "set", observed, null, Fields(("viewed_at", afterSix)));
        watchRef = $"bilibili/{stream}/{seq}";
        r.WriteState("history_item", key, "set", observed + 1, null, Fields(("progress_ms", 123)));
        r.WriteState("history_item", key, "set", start + day + 10, null, Fields(("viewed_at", start + day), ("finished", 1)), ["progress_ms"]);
    });
    Write(BilibiliSchema.Schema, (r, _) =>
    {
        r.WriteState("history_item", "1/archive:7", "set", observed + 2, null, Fields(("account", "1"), ("business", "archive"),
            ("media_key", "av:7"), ("viewed_at", afterSix)));
        Set(r, 41, "media", "av:7", ("media_key", "av:7"), ("bvid", "BV7"), ("title", "Title"), ("author_id", "2"), ("duration_ms", 300));
        Set(r, 42, "user", "2", ("mid", "2"), ("name", "Up"));
        Set(r, 43, "engagement", "1/av:7", ("account", "1"), ("media_key", "av:7"), ("coined_at", start + 3));
        Set(r, 44, "engagement", "1/av:9", ("account", "1"), ("media_key", "av:9"), ("coined_at", start + 31));
        Set(r, 45, "engagement", "1/av:9", ("coins", 1));
    }, peer: true);
    Write(BrowserSchema.Schema, (r, _) =>
    {
        foreach (var (id, at, url) in new[] { ("1", 10, xUrl), ("2", 20, biliUrl), ("3", 40, xUrl) })
            r.WriteEvent("visit", start + 50, Fields(("browser", "chrome"), ("profile_id", "p"), ("visit_id", id), ("url", url),
                ("visited_at", start + at), ("is_local", 1), ("transition", "link")));
    });

    var events = EventQuery.Read(store, range, ["x", "bilibili"], [], null).OrderBy(e => e.At).ToArray();
    EventEntry[] Kind(string source, string kind) => events.Where(e => e.Source == source && e.Kind == kind).ToArray();
    var posts = Kind("x", "post").ToDictionary(e => e.Data["type"]!.ToString());
    Check(posts.Count == 4 && posts["post"].Ref == postRef && posts["post"].Summary == "A & B https://example.org/" &&
        !posts["post"].Data.ContainsKey("to") && posts["reply"].Summary == "reply" && posts["quote"].Summary.Contains("Other") &&
        posts["repost"].Summary == "Long <body>" && posts.Values.Where(e => e != posts["post"]).All(e =>
            e.Data["to"]!["id"]!.ToString() == "20" && e.Data["to"]!["handle"]!.ToString() == "other"), "post types, text and cross-device targets");
    var received = Kind("x", "received").Single();
    Check(Kind("x", "unfollow").Single().Data["user"]!["handle"]!.ToString() == "other", "explicit unfollow");
    async Task<JsonElement[]> ListX(params string[] args)
    {
        using var lines = new StringWriter();
        Check(await Commands.Parse(Commands.Create(null, lines), ["--store", store.Root, "x", ..args])
            .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0, "X snapshot CLI");
        return lines.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonSerializer.Deserialize<JsonElement>(l)).ToArray();
    }
    var reaction = (await ListX("reactions", "--post", "30", "--user", "@Other")).Single();
    Check((await ListX("reactions", "--user", "@unknown")).Length == 0, "handle filter");
    Check(reaction.GetProperty("user").GetProperty("handle").GetString() == "other" &&
        reaction.GetProperty("kind").GetString() == "like" && reaction.GetProperty("ref").GetString()!.StartsWith("x/"), "reaction dedup and self exclusion");
    var following = (await ListX("following")).ToDictionary(x => x.GetProperty("user").GetProperty("user_id").GetString()!);
    Check((await ListX("followers")).Length == 1 && following.Keys.Order().SequenceEqual(["3", "4", "5", "6"]),
        "a late list response or sparse same-ms patch cannot undo a newer state on another device");
    Check(DateTimeOffset.Parse(following["5"].GetProperty("read_at").GetString()!).ToUnixTimeMilliseconds() == start + 30,
        "following reports the observation time, even when sorted by request time");
    Check((await ListX("likes")).Single(x => x.GetProperty("post_id").GetString() == "22").GetProperty("kind").GetString() == "like",
        "initial untimed like visible outside events");
    Check((await ListX("bookmarks")).Single().GetProperty("kind").GetString() == "bookmark", "singular bookmark kind");
    var snapshot = (await ListX("metrics")).Single();
    var metrics = snapshot.GetProperty("metrics");
    foreach (var entry in new[] { snapshot, JsonSerializer.SerializeToElement(posts["post"].Data) })
    {
        var counts = entry.GetProperty("metrics");
        var times = entry.GetProperty("metrics_read_at");
        Check(counts.GetProperty("non_public").GetProperty("clicks").GetInt32() == 4 &&
            counts.GetProperty("organic").GetProperty("views").GetInt32() == 9 &&
            new[] { "non_public", "organic" }.All(key => DateTimeOffset.Parse(times.GetProperty(key).GetString()!).ToUnixTimeMilliseconds() == start &&
                !counts.TryGetProperty(key + "_json", out _) && !times.TryGetProperty(key + "_json", out _)), "metric names and read times");
    }
    Check(metrics.GetProperty("like_count").GetInt64() == 3 && metrics.GetProperty("reply_count").GetInt64() == 0 &&
        posts["post"].Data["metrics"]!["like_count"]!.ToString() == "3", "latest sparse metrics, not accumulated");
    Check(received.Summary == "hi" && received.Data["post"]!["text"]!.ToString() == posts["post"].Summary, "incoming reply");
    var likes = Kind("x", "like");
    Check(likes.Select(e => e.At - start).SequenceEqual([2, 4, 5, 7]) && likes[0].Summary == "Long <body>" &&
        likes[0].Data["after"]!.ToString() == range.Format(start + 1) && likes[1].Data["after"]!.ToString() == range.Format(start - 10) &&
        !likes[2].Data.ContainsKey("after") && likes[3].Data["after"]!.ToString() == range.Format(start + 6) &&
        Kind("x", "bookmark")[0].Data["after"]!.ToString() == range.Format(start + 5), "list prefix, transitions, action and re-like");
    Check(Kind("x", "bookmark").Skip(1).Select(e => (e.Data["id"]!.ToString(), e.At - start, e.Data["after"]!.ToString())).Order()
        .SequenceEqual(new[] { ("91", 50L), ("92", 50), ("93", 52) }.Select(e => (e.Item1, e.Item2, range.Format(start - 40)))), "overlapping refreshes");
    Check(!EventQuery.Read(store, range with { From = start - 100, To = start + 2 }, ["x"], ["like"], null).Any(), "initial list and older pages");
    Check(EventQuery.Read(store, range, ["x"], ["post"], "OTHER").Count() == 3, "match nested data");
    var progress = BilibiliQuery.Read(store, range).Where(e => e.Value.Watch != null).OrderBy(e => e.At).ToArray();
    Check(progress.Select(e => e.At).SequenceEqual([beforeSix, afterSix, start + day]) &&
        progress.All(e => e.Value.Watch!.Key == "1/archive:7") && progress[0].Value.Watch!.ProgressMs == 100 &&
        progress[1].Value.Watch!.ProgressMs == 123 && progress[1].Stamp!.Ref.ToString() == watchRef &&
        progress[1].Stamp!.At == observed, "distinct viewed times, same-time revisions and earliest device");
    var clipped = range with { From = beforeSix, To = afterSix };
    Check(BilibiliQuery.Read(store, clipped).Single().At == beforeSix &&
        !EventQuery.Read(store, clipped, ["bilibili"], ["watch"], null).Any(), "only CLI selects the daily last watch before clipping");
    var watch = Kind("bilibili", "watch");
    Check(watch.Length == 2 && watch[0].At == afterSix && watch[0].Ref == watchRef && watch[0].ObservedAt == observed &&
        watch[0].Data["progress_ms"]!.ToString() == "123" &&
        watch[1].At == start + day && watch[1].Data["progress_ms"] == null && watch[1].Data["finished"]!.GetValue<bool>() &&
        watch.All(e => e.Data["client"]!.ToString() == "phone" && e.Data["author"]!.ToString() == "Up" &&
            e.Summary == "Title" && e.Data["url"]!.ToString().EndsWith("/video/BV7")), "daily watch, earliest device, sparse revisions and unknown");
    var coins = Kind("bilibili", "coin");
    var favorites = Kind("bilibili", "favorite");
    var biliLikes = Kind("bilibili", "like");
    Check(biliLikes.Select(e => e.At - start).SequenceEqual([1, 2, 4]) && biliLikes.Take(2).All(e =>
        e.Data["after"]!.ToString() == range.Format(start - 1)), "Bilibili paged likes use the previous first page");
    Check(coins.Length == 3 && coins[0].At == start + 3 && coins[0].Data["coins"]!.ToString() == "2" && coins[1].Summary == "ep:3" &&
        coins[1].Data["url"]!.ToString().EndsWith("/bangumi/play/ep3") && favorites.Select(e => e.At - start).SequenceEqual([3, 28, 33]) &&
        favorites.Take(2).All(e => e.Data["folder"]!.ToString() == "Music") && coins[0].Ref == tripleRef && favorites[0].Ref == tripleRef &&
        coins[2].Data["coins"]?.ToString() == "1",
        "triple, source times, clear and action fallbacks");
    Check(Kind("bilibili", "comment").Single().Data["to"]!["text"]!.ToString() == "parent" &&
        Kind("bilibili", "received").Single().Data["type"]!.ToString() == "mention", "comment and mention");
    Check(events.All(e => !e.Kind.Contains('_') && e.Kind is not ("action" or "sync" or "media" or "tweet" or "user")),
        "only derived events by default: " + string.Join(",", events.Select(e => e.Kind).Distinct()));
    var rawKinds = EventQuery.Read(store, range, ["x"], ["action", "tweet"], null).Select(e => e.Kind).ToArray();
    Check(rawKinds.SequenceEqual(["action", "action", "action"]), "opt-in generic tables: " + string.Join(",", rawKinds));
    Check(EventQuery.Read(store, range, ["browser"], [], null).Single().At == start + 40, "browser-only excludes site syncs");

    using var output = new StringWriter();
    Check(await Commands.Create(null, output).Parse(["--store", store.Root, "overview", "--from", "2026-07-02", "--to", "2026-07-03",
        "--time-zone", "Asia/Tokyo"]).InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0, "overview");
    var rows = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
    using var detail = new StringWriter();
    Check(await Commands.Create(null, detail).Parse(["--store", store.Root, "day", "--date", "2026-07-02", "--time-zone", "Asia/Tokyo"])
        .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0, "day");
    var devices = JsonSerializer.Deserialize<JsonElement>(detail.ToString()).GetProperty("devices").EnumerateArray()
        .ToDictionary(d => d.GetProperty("device").GetString()!);
    foreach (var group in events.GroupBy(e => (e.Device, e.Source, e.Kind, Date: range.Format(e.At)[..10])))
    {
        var (device, source, kind, date) = group.Key;
        var counts = rows.Single(d => d.GetProperty("date").GetString() == date && d.GetProperty("device").GetString() == device)
            .GetProperty("rows").GetProperty(source);
        Check(counts.GetProperty(kind).GetInt32() == group.Count() && !counts.EnumerateObject().Any(p => p.Name.StartsWith("tweet.") ||
            p.Name.StartsWith("history_item.")), "overview " + kind);
        if (date == "2026-07-02")
            Check(devices[device].GetProperty("rows").GetProperty(source).GetProperty(kind).GetInt32() == group.Count(), "day " + kind);
    }
    Console.WriteLine("PASS: X and Bilibili account events, cross-device merge, overview and sync filtering");
}
finally { temp.Delete(true); }
