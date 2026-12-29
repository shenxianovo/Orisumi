using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Query;

internal sealed partial class SiteQueryChecks
{
    private string WriteX()
    {
        var postRef = "";
        var legacy = XSchema.Schema with
        {
            Kinds = XSchema.Schema.Kinds.Select(k => k.Name switch
            {
                "engagement" => k with { Fields = k.Fields.Where(f => f.Name != "requested_at").ToArray() },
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
            // Historic lists may arrive separately from their engagement flags.
            List(r, 3, """["20","10","14"]""");
            Set(r, 4, "engagement", "1/21", ("liked", 1));
            Set(r, 4, "engagement", "1/22", ("account", "1"), ("post_id", "22"), ("liked", 1));
            r.WriteEvent("action", start + 5, Fields(("account", "1"), ("action", "like"), ("post_id", "23"), ("requested_at", start + 4)));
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
            Set(r, 40, "user", "2", ("handle", "stale"), ("name", "stale"), ("requested_at", start + 20));
            Set(r, 12, "follow", "2/1", ("follower_id", "2"), ("followed_id", "1"), ("read_at", start));
            Set(r, 12, "account_metrics", "1", ("account", "1"), ("followers", 2));
            // A list opened before the peer's unfollow arrives after the peer's confirmation.
            r.WriteEvent("people_read", start + 30, Fields(("account", "1"), ("list", "following"), ("first_page", 1),
                ("user_ids", """["2","5"]"""), ("requested_at", start + 10)));
            foreach (var user in new[] { "2", "5" })
                Set(r, 30, "follow", "1/" + user, ("follower_id", "1"), ("followed_id", user), ("present", 1), ("requested_at", start + 10));
            // Both sparse patches belong to the same request, even though the responses arrived at different times.
            Set(r, 31, "follow", "1/6", ("follower_id", "1"), ("followed_id", "6"), ("present", 1), ("requested_at", start + 10));
            Set(r, 35, "follow", "1/6", ("present", 0), ("requested_at", start + 10));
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
            r.ConfirmField("user", "2", "handle", start + 25, start + 26);
            r.ConfirmField("user", "2", "name", start + 25, start + 26);
            Set(r, 17, "tweet", "20", ("post_id", "20"), ("author_id", "2"), ("text", "Long &lt;body&gt;"), ("text_complete", 1));
            Set(r, 18, "tweet", "40", ("post_id", "40"), ("created_at", start + 9), ("author_id", "2"), ("text", "@me hi"), ("in_reply_to_id", "30"));
            // A second device only saw the mention, without the reply context.
            Set(r, 19, "inbox_message", "1/40", ("account", "1"), ("post_id", "40"), ("kind", "mention"));
            // A late import observed at 12 but read at 0 cannot override the newer live count at 10.
            Set(r, 10, "post_metrics", "30", ("post_id", "30"), ("reply_count", 1));
            Set(r, 20, "post_metrics", "30", ("post_id", "30"), ("like_count", 3));
            Set(r, 21, "post_reaction", "1/30/like/2", ("account", "1"), ("post_id", "30"), ("user_id", "2"), ("kind", "like"));
            Set(r, 21, "follow", "1/2", ("present", 0), ("requested_at", start + 20));
            r.WriteEvent("action", start + 21, Fields(("account","1"), ("user_id","2"), ("action","unfollow"), ("requested_at", start + 20)));
            Set(r, 22, "follow", "1/3", ("present", 0));
            r.WriteEvent("action", start + 24, Fields(("account","1"), ("user_id","3"), ("action","follow"), ("requested_at", start + 23)));
            Set(r, 22, "follow", "1/4", ("present", 0));
            r.WriteEvent("people_read", start + 25, Fields(("account","1"), ("list","following"), ("first_page",1), ("user_ids","[\"4\"]"), ("requested_at", start + 23)));
            r.WriteEvent("people_read", start + 26, Fields(("account","1"), ("list","following"), ("first_page",1), ("user_ids","[\"2\"]"), ("requested_at", start + 19)));
            Set(r, 27, "follow", "1/6", ("follower_id", "1"), ("followed_id", "6"), ("present", 1), ("requested_at", start + 20));
        }, peer: true);
        return postRef;
    }

    private void List(SegmentRound r, int t, string ids, int first = 1, string list = "likes") => r.WriteEvent("list_read", start + t,
        Fields(("account", "1"), ("list", list), ("first_page", first), ("requested_at", start + t), ("post_ids", ids)));

    private Task<JsonElement[]> ListX(params string[] args) => Cli(["x", .. args]);

    private static void Person(JsonElement row, string kind, string field, string id)
    {
        Check(row.GetProperty("kind").GetString() == kind &&
            row.GetProperty(field).GetProperty("user_id").GetString() == id &&
            !row.TryGetProperty(field == "user" ? "author" : "user", out _), kind + " person field");
    }

    private async Task CheckX(EventEntry[] events, string postRef)
    {
        EventEntry[] Kind(string source, string kind) => events.Where(e => e.Source == source && e.Kind == kind).ToArray();
        var posts = Kind("x", "post").ToDictionary(e => e.Data["type"]!.ToString());
        Check(posts.Count == 4 && posts["post"].Ref == postRef && posts["post"].Summary == "A & B https://example.org/" &&
            !posts["post"].Data.ContainsKey("to") && posts["reply"].Summary == "reply" && posts["quote"].Summary.Contains("Other") &&
            posts["repost"].Summary == "Long <body>" && posts.Values.Where(e => e != posts["post"]).All(e =>
                e.Data["to"]!["id"]!.ToString() == "20" && e.Data["to"]!["handle"]!.ToString() == "other"), "post types, text and cross-device targets");
        var received = Kind("x", "received").Single();
        Check(Kind("x", "unfollow").Single().Data["user"]!["handle"]!.ToString() == "other", "explicit unfollow");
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
        var snapshot = (await ListX("metrics", "--time-zone", "Asia/Tokyo")).Single();
        Check(snapshot.GetProperty("read_at").GetString()!.EndsWith("+09:00", StringComparison.Ordinal) &&
            snapshot.GetProperty("metrics_read_at").GetProperty("organic").GetString() ==
                QueryRange.Format(start, QueryRange.ResolveZone("Asia/Tokyo")), "snapshot and metric times use the requested zone");
        Person(snapshot, "metrics", "author", "1");
        var metrics = snapshot.GetProperty("metrics");
        foreach (var entry in new[] { snapshot, JsonElement.Parse(posts["post"].Data.ToJsonString()) })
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
        Check(likes[2].Device != null && likes[0].Device == null && received.Device == null && received.ObservedBy.Count == 2,
            "only actions proven by local events have a device");
    }

    private async Task XLists()
    {
        // A requests at 10, B cancels at 20, A receives the old page at 30.
        // A later confirms two items without changing either local flag.
        File.Delete(store.SegmentPointerFile("facts", "x"));
        Write(XSchema.Schema, (r, _) =>
        {
            void Page(string list, int requested, int observed, string ids) => r.WriteEvent("list_read", start + observed,
                Fields(("account", "7"), ("list", list), ("first_page", 1), ("post_ids", ids), ("requested_at", start + requested)));
            Set(r, 1, "tweet", "73", ("post_id", "73"), ("author_id", "2"));
            Set(r, 2, "engagement", "7/72", ("liked", 1), ("requested_at", start + 1));
            Set(r, 2, "engagement", "7/73", ("bookmarked", 1), ("requested_at", start + 1));
            Page("likes", 5, 8, """["80"]""");
            Page("likes", 5, 9, """["81","80"]"""); // equal request times cannot establish an earlier refresh
            Page("likes", 10, 30, """["74","80","71"]""");
            Page("bookmarks", 10, 30, """["71","33"]""");
            Set(r, 30, "engagement", "7/70", ("liked", 1), ("requested_at", start + 10));
            Set(r, 31, "engagement", "7/70", ("bookmarked", 1), ("requested_at", start + 10));
            r.WriteEvent("action", start + 32, Fields(("account", "7"), ("action", "like"), ("post_id", "72"), ("requested_at", start + 30)));
            Page("bookmarks", 30, 33, """["73"]""");
        });
        Write(XSchema.Schema, (r, _) =>
        {
            Set(r, 21, "engagement", "7/70", ("liked", 0), ("bookmarked", 0), ("requested_at", start + 20));
            foreach (var (id, action) in new[] { ("71", "unlike"), ("71", "unbookmark"), ("73", "unbookmark") })
                r.WriteEvent("action", start + 22, Fields(("account", "7"), ("action", action), ("post_id", id), ("requested_at", start + 20)));
            // B's cancellation response itself arrives after A's new action.
            r.WriteEvent("action", start + 34, Fields(("account", "7"), ("action", "unlike"), ("post_id", "72"), ("requested_at", start + 20)));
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
                ("post_ids", """["201"]"""), ("requested_at", start + 1)));
            r.WriteEvent("list_read", start + 40, Fields(("account", "9"), ("list", "likes"), ("first_page", 1),
                ("post_ids", """["202","201"]"""), ("requested_at", start + 10)));
            r.WriteEvent("list_read", start + 2, Fields(("account", "9"), ("list", "bookmarks"), ("first_page", 1),
                ("post_ids", """["301"]"""), ("requested_at", start + 1)));
            r.WriteEvent("list_read", start + 40, Fields(("account", "9"), ("list", "bookmarks"), ("first_page", 1),
                ("post_ids", """["302"]"""), ("requested_at", start + 10)));
            r.WriteEvent("list_read", start + 60, Fields(("account", "9"), ("list", "bookmarks"), ("first_page", 0),
                ("post_ids", """["301"]"""), ("requested_at", start + 50)));
            var action = r.WriteEvent("action", start + 40, Fields(("account", "9"), ("action", "like"),
                ("post_id", "203"), ("requested_at", start + 10)));
            actionRef = $"x/{stream}/{action}";
            Set(r, 5, "engagement", "8/101", ("liked", 0), ("requested_at", start + 5));
            Set(r, 40, "engagement", "8/101", ("liked", 1), ("requested_at", start + 10));
            Set(r, 40, "follow", "8/101", ("present", 1), ("requested_at", start + 10));
            Set(r, 40, "engagement", "8/102", ("bookmarked", 0), ("requested_at", start + 10));
            Set(r, 5, "engagement", "8/109", ("bookmarked", 0), ("requested_at", start + 5));
            Set(r, 40, "engagement", "8/109", ("bookmarked", 1), ("requested_at", start + 10));
            Set(r, 11, "follow", "8/111", ("present", 0), ("requested_at", start + 10));
            Set(r, 41, "follow", "8/111", ("present", 0), ("requested_at", start + 40));
            r.WriteEvent("list_read", start + 40, Fields(("account", "8"), ("list", "bookmarks"), ("first_page", 1),
                ("post_ids", """["110"]"""), ("requested_at", start + 10)));
            // Unchanged negatives at 20 are persisted only when a stale list actually arrives.
            Set(r, 5, "engagement", "8/103", ("liked", 0), ("requested_at", start + 5));
            Set(r, 5, "follow", "8/103", ("present", 0), ("requested_at", start + 5));
            r.WriteEvent("list_read", start + 30, Fields(("account", "8"), ("list", "likes"), ("first_page", 1),
                ("post_ids", """["103"]"""), ("requested_at", start + 10)));
            r.WriteEvent("people_read", start + 30, Fields(("account", "8"), ("list", "following"), ("first_page", 1),
                ("user_ids", """["103"]"""), ("requested_at", start + 10)));
            Set(r, 30, "engagement", "8/103", ("liked", 0), ("requested_at", start + 20));
            Set(r, 30, "follow", "8/103", ("present", 0), ("requested_at", start + 20));
            foreach (var (table, field) in new[] { ("engagement", "liked"), ("follow", "present") })
            {
                Set(r, 11, table, "8/104", (field, 1), ("requested_at", start + 10));
                r.WriteState(table, "8/104", "set", start + 30, null, Fields((field, 0)), ["requested_at"]);
            }
            Set(r, 40, "engagement", "8/105", ("liked", 0), ("requested_at", start + 25));
            foreach (var t in new[] { 12, 12, 15 })
                r.WriteEvent("action", start + t, Fields(("account", "8"), ("action", "like"), ("post_id", "107")));
        });
        Write(XSchema.Schema, (r, stream) =>
        {
            var page = r.WriteEvent("list_read", start + 30, Fields(("account", "9"), ("list", "likes"), ("first_page", 1),
                ("post_ids", """["202","201"]"""), ("requested_at", start + 20)));
            listRef = $"x/{stream}/{page}";
            var paged = r.WriteEvent("list_read", start + 30, Fields(("account", "9"), ("list", "bookmarks"), ("first_page", 1),
                ("post_ids", """["302","301"]"""), ("requested_at", start + 20)));
            pagedRef = $"x/{stream}/{paged}";
            Set(r, 30, "engagement", "9/203", ("liked", 1), ("requested_at", start + 20));
            var like = Set(r, 30, "engagement", "8/101", ("liked", 1), ("requested_at", start + 20));
            var follow = Set(r, 30, "follow", "8/101", ("present", 1), ("requested_at", start + 20));
            firstLike = $"x/{stream}/{like}";
            firstFollow = $"x/{stream}/{follow}";
            r.WriteEvent("list_read", start + 30, Fields(("account", "8"), ("list", "bookmarks"), ("first_page", 1),
                ("post_ids", """["102","106","110","109"]"""), ("requested_at", start + 20)));
            Set(r, 21, "engagement", "8/104", ("liked", 1), ("requested_at", start + 20));
            Set(r, 21, "follow", "8/104", ("present", 1), ("requested_at", start + 20));
            Set(r, 21, "follow", "8/111", ("present", 1), ("requested_at", start + 20));
            Set(r, 24, "engagement", "8/105", ("liked", 1), ("requested_at", start + 26)); // clock skew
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
    }

    private async Task XSnapshots()
    {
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
    }
}
