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
        Fields(("account", "1"), ("list", list), ("first_page", first), ("started_at", start + t), ("post_ids", ids)));
    void Sync(SegmentRound r, string site, string url, bool browser = false)
    {
        var fields = Fields(("sync_id", site + "-sync"), ("trigger", "alarm"), ("browser_session", "b"),
            ("started_at", start), ("ended_at", start + 30), ("urls_json", $"""["{url}"]"""), ("result", "empty"));
        if (browser) { fields["site"] = site; fields["profile_id"] = "p"; }
        r.WriteEvent(browser ? "site_sync" : "sync", start + 30, fields);
    }
    const string xUrl = "https://x.com/me/likes", biliUrl = "https://www.bilibili.com/history";
    var beforeSix = start + 350 * 60_000;
    var afterSix = start + 370 * 60_000;
    var observed = afterSix + 600_000;
    string postRef = "", watchRef = "", coinRef = "", favoriteRef = "";
    var mainStore = store;
    store = new Store(Path.Combine(temp.FullName, "bilibili-actions"));
    Write(BilibiliSchema.Schema, (r, _) =>
    {
        void Act(int request, int response, string action, string? target = null, string? media = null,
            string? folder = null, int? coins = null) => r.WriteEvent("action", start + response,
                Fields(("account", "1"), ("action", action), ("started_at", start + request), ("target", target),
                    ("media_key", media), ("folder_id", folder), ("coins", coins)));
        Act(9, 10, "follow", target: "mid:7");
        Act(9, 10, "favorite", media: "av:8", folder: "2");
        Act(9, 10, "coin", media: "av:9", coins: 1);
        Set(r, 11, "engagement", "1/av:9", ("coins", 2), ("coined_at", start + 10));
        Act(20, 21, "like", media: "av:10");
        Set(r, 21, "engagement", "1/av:10", ("started_at", start + 20), ("liked", 1));
        Act(10, 40, "unlike", media: "av:10");
        r.ConfirmField("engagement", "1/av:10", "liked", start + 49, start + 50);
        Act(59, 60, "unfollow", target: "mid:7");
        Set(r, 60, "folder_item", "1/2/av:8", ("present", 0));
        Set(r, 60, "follow", "1/mid:11", ("following", 0));
    });
    Write(BilibiliSchema.Schema, (r, _) =>
    {
        Set(r, 130, "follow", "1/mid:7", ("following", 1), ("followed_at", start + 120));
        Set(r, 130, "folder_item", "1/2/av:8", ("present", 1), ("favorited_at", start + 120));
    }, peer: true);
    async Task<JsonElement[]> Cli(params string[] args)
    {
        using var lines = new StringWriter();
        Check(await Commands.Parse(Commands.Create(null, lines), ["--store", store.Root, ..args])
            .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0, $"CLI {args[0]}");
        return lines.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonSerializer.Deserialize<JsonElement>(l)).ToArray();
    }
    string[] biliArgs = ["events", "--source", "bilibili", "--from", "2026-07-02", "--to", "2026-07-02", "--time-zone", "Asia/Tokyo"];
    var biliEvents = await Cli(biliArgs);
    var followsOnly = await Cli([..biliArgs, "--kind", "follow"]);
    Check(followsOnly.Select(e => e.GetRawText()).SequenceEqual(biliEvents.Where(e => e.GetProperty("kind").GetString() == "follow")
        .Select(e => e.GetRawText())), "explicit follow uses only the derived reader, excluding negative rows");
    Check((await Cli("raw", "tables")).Single(t => t.GetProperty("table").GetString() == "bilibili.follow")
        .GetProperty("has_reader").GetBoolean(), "follow table is covered by the Bilibili reader");
    var interactions = BilibiliQuery.Read(store, range).OrderBy(e => e.At).ToArray();
    Check(interactions.Where(e => e.Value.Kind == "like").Select(e => e.At).SequenceEqual([start + 21]),
        "a late unlike response does not split a newer like from its confirmation");
    Check(EventQuery.Read(store, range, ["bilibili"], ["action"], null).Any(e => e.At == start + 40 && e.Data["action"]!.ToString() == "unlike"),
        "raw action time is the response, not the start");
    foreach (var kind in new[] { "follow", "favorite" })
    {
        var periods = interactions.Where(e => e.Value.Kind == kind).ToArray();
        Check(periods.Length == 2 && periods[0].At == start + 10 && periods[0].Value.Device != null &&
            periods[1].At == start + 120 && periods[1].Value.Device == null,
            $"a removal separates the earlier local {kind} from a later account action");
    }
    Check(interactions.Single(e => e.Value.Kind == "coin").Value.Coins == 1, "coin action amount overrides a later cumulative balance");
    store = mainStore;

    var legacy = XSchema.Schema with
    {
        Kinds = XSchema.Schema.Kinds.Select(k => k.Name switch
        {
            "engagement" => k with { Fields = k.Fields.Where(f => f.Name != "started_at").ToArray() },
            "post_metrics" => k with { Fields = k.Fields.Where(f => f.Name != "account").ToArray() },
            _ => k
        }).ToArray()
    };
    Write(legacy, (r, stream) =>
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
        Set(r, 12, "account_metrics", "1", ("account", "1"), ("followers", 2));
        // A list opened before the peer's unfollow arrives after the peer's confirmation.
        r.WriteEvent("people_read", start + 30, Fields(("account", "1"), ("list", "following"), ("first_page", 1),
            ("user_ids", """["2","5"]"""), ("started_at", start + 10)));
        foreach (var user in new[] { "2", "5" })
            Set(r, 30, "follow", "1/" + user, ("follower_id", "1"), ("followed_id", user), ("present", 1), ("started_at", start + 10));
        // Both sparse patches belong to the same request, even though the responses arrived at different times.
        Set(r, 31, "follow", "1/6", ("follower_id", "1"), ("followed_id", "6"), ("present", 1), ("started_at", start + 10));
        Set(r, 35, "follow", "1/6", ("present", 0), ("started_at", start + 10));
        Set(r, 12, "post_metrics", "30", ("post_id", "30"), ("like_count", 2), ("reply_count", 0), ("read_at", start),
            ("non_public_json", """{"clicks":4}"""), ("organic_json", """{"views":9}"""));
        // Two devices page through the same list at once.
        List(r, -40, """["90"]""", list: "bookmarks");
        List(r, 50, """["91","92"]""", list: "bookmarks");
        List(r, 52, """["93","90"]""", 0, "bookmarks");
        Sync(r, "x", xUrl);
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
        // A late import observed at 12 but read at 0 cannot override the newer live count at 10.
        Set(r, 10, "post_metrics", "30", ("post_id", "30"), ("reply_count", 1));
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
            Fields(("account", "1"), ("list", "likes"), ("first_page", first), ("started_at", start + t - 2), ("keys_json", ids)));
        Likes(-1, 1, """["av:1"]""");
        Likes(1, 1, """["av:3"]""");
        Likes(2, 0, """["av:2","av:1","av:4"]""");
        var coin = r.WriteEvent("action", start + 4, Fields(("action", "coin"), ("account", "1"), ("media_key", "av:7"), ("coins", 2)));
        var favorite = r.WriteEvent("action", start + 4, Fields(("action", "favorite"), ("account", "1"), ("media_key", "av:7")));
        coinRef = $"bilibili/{stream}/{coin}";
        favoriteRef = $"bilibili/{stream}/{favorite}";
        Set(r, 24, "engagement", "1/av:7", ("account", "1"), ("media_key", "av:7"), ("coined_at", start + 3), ("coins", 2));
        Set(r, 25, "folder", "1/8", ("account", "1"), ("folder_id", "8"), ("name", "Music"));
        Set(r, 26, "folder_item", "1/8/av:7", ("account", "1"), ("folder_id", "8"), ("media_key", "av:7"), ("favorited_at", start + 3), ("present", 1));
        r.WriteState("folder_item", "1/8/av:7", "set", start + 27, null, Fields(("present", 0)), clearedFields: ["favorited_at"]);
        r.WriteEvent("action", start + 28, Fields(("action", "favorite"), ("account", "1"), ("media_key", "av:7"), ("folder_id", "8")));
        r.WriteEvent("action", start + 29, Fields(("action", "coin"), ("account", "1"), ("media_key", "ep:3"), ("coins", 1)));
        r.WriteEvent("action", start + 6, Fields(("account", "1"), ("action", "reply"), ("comment_id", "9")));
        Set(r, 30, "comment", "9", ("rpid", "9"), ("media_key", "av:7"), ("author_id", "1"), ("text", "ok"), ("created_at", start + 5), ("parent_id", "10"));
        Set(r, 31, "comment", "10", ("rpid", "10"), ("author_id", "2"), ("text", "parent"), ("created_at", start + 4));
        Set(r, 32, "inbox_message", "1/at/11", ("account", "1"), ("kind", "at"), ("message_id", "11"), ("media_key", "cv:1"),
            ("sender_id", "2"), ("happened_at", start + 6), ("source_text", "hello"));
        // Added again today, but the first list read afterwards only has the folder it has been in for months.
        r.WriteEvent("action", start + 33, Fields(("action", "favorite"), ("account", "1"), ("media_key", "av:50")));
        Set(r, 34, "folder_item", "1/8/av:50", ("account", "1"), ("folder_id", "8"), ("media_key", "av:50"), ("favorited_at", start - 90 * day), ("present", 1));
        Sync(r, "bilibili", biliUrl);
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
        Sync(r, "x", xUrl, browser: true);
        Sync(r, "bilibili", biliUrl, browser: true);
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
    Task<JsonElement[]> ListX(params string[] args) => Cli(["x", .. args]);
    static void Person(JsonElement row, string kind, string field, string id)
    {
        Check(row.GetProperty("kind").GetString() == kind &&
            row.GetProperty(field).GetProperty("user_id").GetString() == id &&
            !row.TryGetProperty(field == "user" ? "author" : "user", out _), kind + " person field");
    }
    var reaction = (await ListX("reactions", "--post", "30", "--user", "@Other")).Single();
    Check((await ListX("reactions", "--user", "@unknown")).Length == 0, "handle filter");
    Check(reaction.GetProperty("user").GetProperty("handle").GetString() == "other" &&
        reaction.GetProperty("kind").GetString() == "like" && reaction.GetProperty("ref").GetString()!.StartsWith("x/"), "reaction dedup and self exclusion");
    var following = (await ListX("following")).ToDictionary(x => x.GetProperty("user").GetProperty("user_id").GetString()!);
    Person((await ListX("followers", "--user", "@other")).Single(), "follower", "user", "2");
    Person((await ListX("following", "--user", "3")).Single(), "following", "user", "3");
    Person((await ListX("account", "--account", "1")).Single(), "account", "user", "1");
    Check(following["3"].GetProperty("device").GetString() != null &&
        following["5"].GetProperty("device").ValueKind == JsonValueKind.Null &&
        reaction.GetProperty("device_name").ValueKind == JsonValueKind.Null &&
        reaction.GetProperty("observed_by").GetArrayLength() > 0, "snapshot ownership requires a confirmed local action");
    Check(following.Keys.Order().SequenceEqual(["3", "4", "5", "6"]),
        "a late list response or sparse same-ms patch cannot undo a newer state on another device");
    Check(DateTimeOffset.Parse(following["5"].GetProperty("read_at").GetString()!).ToUnixTimeMilliseconds() == start + 30,
        "following reports the observation time, even when sorted by request time");
    Check((await ListX("likes")).Single(x => x.GetProperty("post_id").GetString() == "22").GetProperty("kind").GetString() == "like",
        "initial untimed like visible outside events");
    Person((await ListX("likes", "--author", "@Other")).Single(), "like", "author", "2");
    Check((await ListX("bookmarks")).Select(x => x.GetProperty("post_id").GetString()).Order()
        .SequenceEqual(["23", "90", "91", "92", "93"]), "bookmarks include list-only observations");
    foreach (var list in new[] { "likes", "bookmarks" })
        Check(Commands.Parse(Commands.Create(), ["x", list, "--user", "2"]).Errors.Count > 0, "removed --user on " + list);
    var snapshot = (await ListX("metrics")).Single();
    Person(snapshot, "metrics", "author", "1");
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
    Check(metrics.GetProperty("like_count").GetInt64() == 3 && metrics.GetProperty("reply_count").GetInt64() == 1 &&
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
    Check(watch[0].Device == null && watch[0].DeviceName == null &&
        watch[0].ObservedBy.Select(o => o.Device).Distinct().Count() == 2 && watch[0].ObservedBy[0].Ref == watchRef,
        "a phone history item is observed on both computers, attributed to neither");
    var coins = Kind("bilibili", "coin");
    var favorites = Kind("bilibili", "favorite");
    var biliLikes = Kind("bilibili", "like");
    Check(biliLikes.Select(e => e.At - start).SequenceEqual([1, 2]) && biliLikes.All(e =>
        e.Data["after"]!.ToString() == range.Format(start - 3)), "Bilibili paged likes use the previous first page");
    Check(coins.Length == 3 && coins[0].At == start + 3 && coins[0].Data["coins"]!.ToString() == "2" && coins[1].Summary == "ep:3" &&
        coins[1].Data["url"]!.ToString().EndsWith("/bangumi/play/ep3") && favorites.Select(e => e.At - start).SequenceEqual([3, 28, 33]) &&
        favorites.Take(2).All(e => e.Data["folder"]!.ToString() == "Music") && coins[0].Ref == coinRef && favorites[0].Ref == favoriteRef &&
        coins[2].Data["coins"]?.ToString() == "1",
        "distinct actions, source times, clear and action fallbacks");
    Check(coins[0].Device != null && favorites[0].Device == coins[0].Device &&
        Kind("bilibili", "comment").Single().Device == coins[0].Device && Kind("bilibili", "received").Single().Device == null &&
        likes[2].Device != null && likes[0].Device == null && received.Device == null && received.ObservedBy.Count == 2,
        "only actions proven by local events have a device");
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
    var report = JsonSerializer.Deserialize<JsonElement>(detail.ToString());
    var devices = report.GetProperty("devices").EnumerateArray()
        .ToDictionary(d => d.GetProperty("device").GetString()!);
    Check(devices.Values.All(d => !d.GetProperty("rows").TryGetProperty("bilibili", out var b) ||
        !b.TryGetProperty("watch", out _)), "shared watches are excluded from device counts");
    foreach (var group in events.GroupBy(e => (e.Device, e.Source, e.Kind, Date: range.Format(e.At)[..10],
        Account: e.Device == null ? e.Data["account"]!.ToString() : null)))
    {
        var (device, source, kind, date, account) = group.Key;
        JsonElement Counts(JsonElement row) => device != null ? row.GetProperty("rows").GetProperty(source) :
            row.GetProperty("accounts").EnumerateArray().Single(a => a.GetProperty("source").GetString() == source &&
                a.GetProperty("account").GetString() == account).GetProperty("rows");
        var counts = Counts(rows.Single(d => d.GetProperty("date").GetString() == date && d.GetProperty("device").GetString() == device));
        Check(counts.GetProperty(kind).GetInt32() == group.Count() && !counts.EnumerateObject().Any(p => p.Name.StartsWith("tweet.") ||
            p.Name.StartsWith("history_item.")), "overview " + kind);
        if (date == "2026-07-02")
            Check(Counts(device == null ? report : devices[device]).GetProperty(kind).GetInt32() == group.Count(), "day " + kind);
    }

    // A requests at 10, B cancels at 20, A receives the old page at 30.
    // A later confirms two items without changing either local flag.
    File.Delete(store.SegmentPointerFile("facts", "x"));
    Write(XSchema.Schema, (r, _) =>
    {
        void Page(string list, int requested, int observed, string ids) => r.WriteEvent("list_read", start + observed,
            Fields(("account", "7"), ("list", list), ("first_page", 1), ("post_ids", ids), ("started_at", start + requested)));
        Set(r, 1, "tweet", "73", ("post_id", "73"), ("author_id", "2"));
        Set(r, 2, "engagement", "7/72", ("liked", 1), ("started_at", start + 1));
        Set(r, 2, "engagement", "7/73", ("bookmarked", 1), ("started_at", start + 1));
        Page("likes", 5, 8, """["80"]""");
        Page("likes", 5, 9, """["81","80"]"""); // equal request times cannot establish an earlier refresh
        Page("likes", 10, 30, """["74","80","71"]""");
        Page("bookmarks", 10, 30, """["71","33"]""");
        Set(r, 30, "engagement", "7/70", ("liked", 1), ("started_at", start + 10));
        Set(r, 31, "engagement", "7/70", ("bookmarked", 1), ("started_at", start + 10));
        r.WriteEvent("action", start + 32, Fields(("account", "7"), ("action", "like"), ("post_id", "72"), ("started_at", start + 30)));
        Page("bookmarks", 30, 33, """["73"]""");
    });
    Write(XSchema.Schema, (r, _) =>
    {
        Set(r, 21, "engagement", "7/70", ("liked", 0), ("bookmarked", 0), ("started_at", start + 20));
        foreach (var (id, action) in new[] { ("71", "unlike"), ("71", "unbookmark"), ("73", "unbookmark") })
            r.WriteEvent("action", start + 22, Fields(("account", "7"), ("action", action), ("post_id", id), ("started_at", start + 20)));
        // B's cancellation response itself arrives after A's new action.
        r.WriteEvent("action", start + 34, Fields(("account", "7"), ("action", "unlike"), ("post_id", "72"), ("started_at", start + 20)));
    }, peer: true);
    var restored = EventQuery.Read(store, range, ["x"], ["like", "bookmark"], null)
        .Where(e => e.Data["account"]!.ToString() == "7").OrderBy(e => e.At).ToArray();
    Check(restored.Select(e => (e.Data["id"]!.ToString(), e.At - start)).SequenceEqual([("74", 30L), ("72", 32L), ("73", 33L)]) &&
        restored[0].Data["after"]!.ToString() == range.Format(start + 5) && !restored[1].Data.ContainsKey("after") &&
        restored[2].Data["after"]!.ToString() == range.Format(start + 20), "request-time bounds with observation-time events");
    var currentLikes = await ListX("likes", "--account", "7");
    Check(currentLikes.Select(x => x.GetProperty("post_id").GetString()).Order().SequenceEqual(["72", "74", "80", "81"]),
        "only fresh likes survive cancellation");
    var mark = (await ListX("bookmarks", "--account", "7")).Single();
    Check(mark.GetProperty("post_id").GetString() == "73" &&
        DateTimeOffset.Parse(mark.GetProperty("read_at").GetString()!).ToUnixTimeMilliseconds() == start + 33,
        "fresh bookmark list restores the item at observation time and excludes repost wrappers");
    Person((await ListX("bookmarks", "--author", "2")).Single(), "bookmark", "author", "2");
    Check((await ListX("bookmarks", "--author", "@unknown")).Length == 0, "bookmark author filter");
    // Requests on A at 10 finish after requests on B at 20. Both the lower bound and
    // the first actual observation must be chosen before clipping the query range.
    File.Delete(store.SegmentPointerFile("facts", "x"));
    string firstLike = "", firstFollow = "", actionRef = "", listRef = "", pagedRef = "";
    Write(XSchema.Schema, (r, stream) =>
    {
        r.WriteEvent("list_read", start + 2, Fields(("account", "9"), ("list", "likes"), ("first_page", 1),
            ("post_ids", """["201"]"""), ("started_at", start + 1)));
        r.WriteEvent("list_read", start + 40, Fields(("account", "9"), ("list", "likes"), ("first_page", 1),
            ("post_ids", """["202","201"]"""), ("started_at", start + 10)));
        r.WriteEvent("list_read", start + 2, Fields(("account", "9"), ("list", "bookmarks"), ("first_page", 1),
            ("post_ids", """["301"]"""), ("started_at", start + 1)));
        r.WriteEvent("list_read", start + 40, Fields(("account", "9"), ("list", "bookmarks"), ("first_page", 1),
            ("post_ids", """["302"]"""), ("started_at", start + 10)));
        r.WriteEvent("list_read", start + 60, Fields(("account", "9"), ("list", "bookmarks"), ("first_page", 0),
            ("post_ids", """["301"]"""), ("started_at", start + 50)));
        var action = r.WriteEvent("action", start + 40, Fields(("account", "9"), ("action", "like"),
            ("post_id", "203"), ("started_at", start + 10)));
        actionRef = $"x/{stream}/{action}";
        Set(r, 5, "engagement", "8/101", ("liked", 0), ("started_at", start + 5));
        Set(r, 40, "engagement", "8/101", ("liked", 1), ("started_at", start + 10));
        Set(r, 40, "follow", "8/101", ("present", 1), ("started_at", start + 10));
        Set(r, 40, "engagement", "8/102", ("bookmarked", 0), ("started_at", start + 10));
        Set(r, 5, "engagement", "8/109", ("bookmarked", 0), ("started_at", start + 5));
        Set(r, 40, "engagement", "8/109", ("bookmarked", 1), ("started_at", start + 10));
        Set(r, 11, "follow", "8/111", ("present", 0), ("started_at", start + 10));
        Set(r, 41, "follow", "8/111", ("present", 0), ("started_at", start + 40));
        r.WriteEvent("list_read", start + 40, Fields(("account", "8"), ("list", "bookmarks"), ("first_page", 1),
            ("post_ids", """["110"]"""), ("started_at", start + 10)));
        // Unchanged negatives at 20 are persisted only when a stale list actually arrives.
        Set(r, 5, "engagement", "8/103", ("liked", 0), ("started_at", start + 5));
        Set(r, 5, "follow", "8/103", ("present", 0), ("started_at", start + 5));
        r.WriteEvent("list_read", start + 30, Fields(("account", "8"), ("list", "likes"), ("first_page", 1),
            ("post_ids", """["103"]"""), ("started_at", start + 10)));
        r.WriteEvent("people_read", start + 30, Fields(("account", "8"), ("list", "following"), ("first_page", 1),
            ("user_ids", """["103"]"""), ("started_at", start + 10)));
        Set(r, 30, "engagement", "8/103", ("liked", 0), ("started_at", start + 20));
        Set(r, 30, "follow", "8/103", ("present", 0), ("started_at", start + 20));
        foreach (var (table, field) in new[] { ("engagement", "liked"), ("follow", "present") })
        {
            Set(r, 11, table, "8/104", (field, 1), ("started_at", start + 10));
            r.WriteState(table, "8/104", "set", start + 30, null, Fields((field, 0)), ["started_at"]);
        }
        Set(r, 40, "engagement", "8/105", ("liked", 0), ("started_at", start + 25));
        foreach (var t in new[] { 12, 12, 15 })
            r.WriteEvent("action", start + t, Fields(("account", "8"), ("action", "like"), ("post_id", "107")));
    });
    Write(XSchema.Schema, (r, stream) =>
    {
        var page = r.WriteEvent("list_read", start + 30, Fields(("account", "9"), ("list", "likes"), ("first_page", 1),
            ("post_ids", """["202","201"]"""), ("started_at", start + 20)));
        listRef = $"x/{stream}/{page}";
        var paged = r.WriteEvent("list_read", start + 30, Fields(("account", "9"), ("list", "bookmarks"), ("first_page", 1),
            ("post_ids", """["302","301"]"""), ("started_at", start + 20)));
        pagedRef = $"x/{stream}/{paged}";
        Set(r, 30, "engagement", "9/203", ("liked", 1), ("started_at", start + 20));
        var like = Set(r, 30, "engagement", "8/101", ("liked", 1), ("started_at", start + 20));
        var follow = Set(r, 30, "follow", "8/101", ("present", 1), ("started_at", start + 20));
        firstLike = $"x/{stream}/{like}";
        firstFollow = $"x/{stream}/{follow}";
        r.WriteEvent("list_read", start + 30, Fields(("account", "8"), ("list", "bookmarks"), ("first_page", 1),
            ("post_ids", """["102","106","110","109"]"""), ("started_at", start + 20)));
        Set(r, 21, "engagement", "8/104", ("liked", 1), ("started_at", start + 20));
        Set(r, 21, "follow", "8/104", ("present", 1), ("started_at", start + 20));
        Set(r, 21, "follow", "8/111", ("present", 1), ("started_at", start + 20));
        Set(r, 24, "engagement", "8/105", ("liked", 1), ("started_at", start + 26)); // clock skew
    }, peer: true);
    var early = EventQuery.Read(store, range with { To = start + 35 }, ["x"], ["like"], null)
        .Where(e => e.Data["account"]!.ToString() == "9").ToArray();
    Check(early.Length == 1 && early[0].Ref == listRef && early[0].At == start + 30 &&
        early[0].Data["id"]!.ToString() == "202" && early[0].Data["after"]!.ToString() == range.Format(start + 1),
        "a repeated list anchor keeps the earliest observation without dating the initial list");
    var pagedEarly = EventQuery.Read(store, range with { To = start + 35 }, ["x"], ["bookmark"], null)
        .Where(e => e.Data["account"]!.ToString() == "9").ToArray();
    Check(pagedEarly.Length == 1 && pagedEarly[0].Ref == pagedRef && pagedEarly[0].At == start + 30 &&
        pagedEarly[0].Data["id"]!.ToString() == "302" && pagedEarly[0].Data["after"]!.ToString() == range.Format(start + 1),
        "a later page connects the prefix after another device already saw the item");
    var explicitLike = EventQuery.Read(store, range, ["x"], ["like"], null).Single(e => e.Data["id"]!.ToString() == "203");
    Check(explicitLike.Ref == actionRef && explicitLike.At == start + 40 && !explicitLike.Data.ContainsKey("after"),
        "explicit action wins over an earlier flag observation");
    var merged = EventQuery.Read(store, range with { To = start + 35 }, ["x"], ["like", "bookmark"], null)
        .Where(e => e.Data["account"]!.ToString() == "8").ToLookup(e => e.Data["id"]!.ToString());
    Check(merged["101"].Single().At == start + 30 && merged["101"].Single().Ref == firstLike &&
        merged["101"].Single().Data["after"]!.ToString() == range.Format(start + 5), "earliest observation survives clipping");
    foreach (var id in new[] { "102", "106" })
        Check(merged[id].Single().At == start + 30 && merged[id].Single().Data["after"]!.ToString() == range.Format(start + 10),
            "late cancellation and refresh bound use request time");
    Check(merged["109"].Single().At == start + 30 && merged["109"].Single().Data["after"]!.ToString() == range.Format(start + 5),
        "a list after its anchor can still be the earliest confirmation after a cancellation");
    Check(!merged["105"].Any(), "no inverted interval on clock skew");
    Check(merged["107"].Select(e => e.At - start).Order().SequenceEqual([12L, 15L]), "distinct actions split a positive span");
    var renewed = (await ListX("likes", "--account", "8", "--post", "107")).Single();
    Check(DateTimeOffset.Parse(renewed.GetProperty("read_at").GetString()!).ToUnixTimeMilliseconds() == start + 15 &&
        !renewed.TryGetProperty("confirmed_at", out _), "a distinct positive action starts a new snapshot period");
    foreach (var (list, first) in new[] { ("likes", firstLike), ("following", firstFollow) })
    {
        var current = (await ListX(list, "--account", "8")).ToDictionary(row => list == "likes"
            ? row.GetProperty("post_id").GetString()! : row.GetProperty("user").GetProperty("user_id").GetString()!);
        Check(current["101"].GetProperty("ref").GetString() == first &&
            DateTimeOffset.Parse(current["101"].GetProperty("read_at").GetString()!).ToUnixTimeMilliseconds() == start + 30,
            "earliest snapshot observation for " + list);
        if (list == "following") Check(!current.ContainsKey("111"), "confirmed local negative supersedes a peer follow");
        Check(!current.ContainsKey("103") && !current.ContainsKey("104"), "stale list and explicitly unknown start for " + list);
    }
    // Two ordinary browser sessions have no sync ID. The continuation belongs to Chrome's first page.
    store = new Store(Path.Combine(temp.FullName, "memberships"));
    using (var chrome = new SegmentStreamWriter(store.Root, BilibiliSchema.Schema, "web", "chrome", config, clockUtcMs: () => start))
    using (var edge = new SegmentStreamWriter(store.Root, BilibiliSchema.Schema, "web", "edge", config, clockUtcMs: () => start))
    {
        void Page(SegmentStreamWriter writer, string account, int? request, int response, int first, string ids) =>
            writer.Run(r => r.WriteEvent("list_read", start + response, Fields(("account", account), ("list", "likes"),
                ("first_page", first), ("started_at", start + request), ("keys_json", ids))));
        Page(chrome, "1", 1, 5, 1, """["av:1"]""");
        Page(chrome, "1", 6, 7, 1, """["av:2"]""");
        Page(edge, "1", 8, 9, 1, """["av:3"]""");
        Page(chrome, "1", 10, 11, 0, """["av:1"]""");
        Page(edge, "2", null, 5, 1, """["av:4"]""");
        Page(edge, "2", 10, 11, 1, """["av:5","av:4"]""");
        chrome.Run(r =>
        {
            r.WriteEvent("action", start + 13, Fields(("account", "1"), ("action", "favorite"), ("media_key", "av:91")));
            r.WriteEvent("action", start + 15, Fields(("account", "1"), ("action", "follow"), ("target", "mid:10")));
            Set(r, 16, "follow", "1/mid:10", ("following", 1), ("followed_at", start + 14));
            Set(r, 20, "follow", "1/mid:9", ("following", 1));
            Set(r, 20, "folder_item", "1/10/av:11", ("present", 1));
            Set(r, 20, "engagement", "1/av:12", ("liked", 1));
            return 0;
        });
        edge.Run(r =>
        {
            r.ConfirmField("follow", "1/mid:9", "following", start + 40, start + 41);
            r.ConfirmField("folder_item", "1/10/av:11", "present", start + 40, start + 41);
            r.ConfirmField("engagement", "1/av:12", "liked", start + 40, start + 41);
            return 0;
        });
    }
    Write(BilibiliSchema.Schema, (r, _) =>
    {
        Set(r, 31, "follow", "1/mid:9", ("following", 0), ("started_at", start + 30));
        Set(r, 31, "folder_item", "1/10/av:11", ("present", 0), ("started_at", start + 30));
        Set(r, 31, "engagement", "1/av:12", ("liked", 0), ("started_at", start + 30));
    }, peer: true);
    var changes = BilibiliQuery.Read(store, range).OrderBy(e => e.At).ToArray();
    Check(changes.Where(e => e.At < start + 12).Single().Value is { Kind: "like", MediaKey: "av:2" } prefix &&
        prefix.After == start + 1, "same-stream connections never mix pages and missing request time supplies no bound");
    Check(changes.Single(e => e.Value.MediaKey == "av:91").Value is { Kind: "favorite", Device: not null },
        "a favorite never implies a like or coin");
    var direct = changes.Single(e => e.Value.Target == "mid:10");
    Check(direct.At == start + 14 && direct.Value.Device != null && direct.Stamp!.Observations.Count == 2,
        "a local follow and service timestamp describe one action");
    var again = changes.Where(e => e.At == start + 41).ToArray();
    Check(again.Select(e => e.Value.Kind).Order().SequenceEqual(["favorite", "follow", "like"]) &&
        again.All(e => e.Value.Device == null && e.Value.After == start + 30), "Bilibili confirmations after a peer removal");

    store = new Store(Path.Combine(temp.FullName, "repeated-reads"));
    Write(XSchema.Schema, (r, _) =>
    {
        for (var i = 1; i <= 20; i++) List(r, i, """["30"]""", list: "bookmarks");
        Set(r, 1, "account_metrics", "1", ("followers", 3));
        r.ConfirmField("account_metrics", "1", "followers", start + 2, start + 3);
        Set(r, 10, "account_metrics", "1", ("posts", 42));
    });
    Write(XSchema.Schema, (r, _) =>
    {
        List(r, 21, """["30"]""", list: "bookmarks");
        List(r, 22, """["30"]""", list: "bookmarks");
    }, peer: true);
    var repeated = (await ListX("bookmarks")).Single();
    var observers = repeated.GetProperty("observed_by").EnumerateArray().ToArray();
    Check(observers.Length == 2 && observers[0].GetProperty("ref").GetString() == repeated.GetProperty("ref").GetString() &&
        observers.All(o => o.GetProperty("ref").GetString()!.EndsWith("/1", StringComparison.Ordinal)) &&
        DateTimeOffset.Parse(repeated.GetProperty("confirmed_at").GetString()!).ToUnixTimeMilliseconds() == start + 22,
        "repeated lists cite just the first observation on each device and the latest confirmation");
    var accountStats = (await ListX("account")).Single();
    Check(!accountStats.TryGetProperty("confirmed_at", out _) &&
        accountStats.GetProperty("metrics_confirmed_at").TryGetProperty("followers", out _),
        "an older field confirmation does not date the latest counter");

    store = new Store(Path.Combine(temp.FullName, "repost"));
    string repostAction = "";
    Write(XSchema.Schema, (r, stream) =>
    {
        Set(r, 3, "tweet", "31", ("author_id", "1"), ("retweet_of_id", "30"), ("created_at", start + 1));
        var seq = r.WriteEvent("action", start + 5, Fields(("account", "1"), ("action", "repost"),
            ("post_id", "30"), ("repost_id", "31")));
        repostAction = $"x/{stream}/{seq}";
    });
    var reposted = EventQuery.Read(store, range, ["x"], ["post"], null).Single();
    Check(reposted.Device != null && reposted.ObservedBy.Single().Ref == reposted.Ref &&
        reposted.Data["action_ref"]?.ToString() == repostAction, "earlier tweet evidence does not hide the local repost action");

    // Only the new segment survives a filtered transfer. Its baseline is visible without replaying an action.
    store = new Store(Path.Combine(temp.FullName, "latest"));
    var clock = start;
    var nextMonth = start + 32 * day;
    using (var writer = new SegmentStreamWriter(store.Root, XSchema.Schema, "web", configJson: config, clockUtcMs: () => clock))
    {
        writer.Run(r =>
        {
            Set(r, 5, "engagement", "1/42", ("account", "1"), ("liked", 1));
            Set(r, 5, "engagement", "1/44", ("account", "1"), ("liked", 1));
            Set(r, 5, "follow", "1/9", ("present", 1));
            Set(r, 4, "tweet", "45", ("author_id", "9"));
            Set(r, 5, "post_metrics", "45", ("like_count", 5));
            Set(r, 6, "post_metrics", "45", ("account", "1"));
            Set(r, 6, "post_metrics", "46", ("like_count", 6));
            r.SetProgress("x-author:46", "1");
            r.ConfirmField("engagement", "1/42", "liked", start + 9, start + 10);
            r.ConfirmField("post_metrics", "45", "like_count", start + 9, start + 10);
            return 0;
        });
        clock = nextMonth;
        writer.Run(r => r.WriteState("engagement", "1/42", "set", clock + 1, null, Fields(("bookmarked", 1))));
        writer.Run(r =>
        {
            // This observation was queued before rollover and delivered into the new segment.
            r.ConfirmField("engagement", "1/44", "liked", start + 9, start + 10);
            return 0;
        });
        var all = (await ListX("likes", "--post", "42")).Single();
        Check(all.GetProperty("observed_by").GetArrayLength() == 1, "no repeated confirmation from carry");
        Check((await ListX("metrics", "--post", "45")).Single().GetProperty("account").GetString() == "9",
            "the tweet's author takes precedence over the carried fallback");
        var old = store.LatestSegments("facts", "x", writer.StreamId)[0].Path;
        Store.SetReadOnly(old, false);
        File.Delete(old);
    }
    var baseline = (await ListX("likes", "--post", "42")).Single();
    Check(baseline.GetProperty("post_id").GetString() == "42" &&
        DateTimeOffset.Parse(baseline.GetProperty("read_at").GetString()!).ToUnixTimeMilliseconds() == start + 5 &&
        DateTimeOffset.Parse(baseline.GetProperty("confirmed_at").GetString()!).ToUnixTimeMilliseconds() == start + 10 &&
        (await ListX("following", "--account", "1")).Length == 1, "current likes and follows include carry-only baselines");
    var carriedMetric = (await ListX("metrics", "--account", "1")).Single();
    Check(carriedMetric.GetProperty("post_id").GetString() == "45" &&
        !carriedMetric.GetProperty("metrics").TryGetProperty("account", out _) &&
        carriedMetric.GetProperty("metrics").GetProperty("like_count").GetInt64() == 5 &&
        carriedMetric.GetProperty("metrics_confirmed_at").TryGetProperty("like_count", out _),
        "carried author evidence identifies post 45 while the private cursor alone cannot identify post 46");
    Check(!XQuery.Read(store, range with { From = nextMonth, To = nextMonth + day }).Any(),
        "unchanged carry and its inherited confirmation do not create a new activity");

    Write(XSchema.Schema, (r, _) =>
    {
        foreach (var id in new[] { "42", "44" })
            Set(r, 7, "engagement", "1/" + id, ("liked", 0));
    }, peer: true);
    var reappeared = XQuery.Read(store, range).Where(e => e.Value.Kind == "like").ToArray();
    Check(reappeared.Length == 1 && reappeared[0].Value.Id == "44" && reappeared[0].At == start + 10,
        "a delayed confirmation is new evidence, an inherited one at the same time is baseline only");

    Console.WriteLine("PASS: X and Bilibili account events, cross-device merge, overview and sync filtering");
}
finally { temp.Delete(true); }
