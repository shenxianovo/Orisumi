using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Query;

internal sealed partial class SiteQueryChecks
{
    private async Task BilibiliActions()
    {
        var mainStore = store;
        store = new Store(Path.Combine(temp.FullName, "bilibili-actions"));
        Write(BilibiliSchema.Schema, (r, _) =>
        {
            void Act(int request, int response, string action, string? target = null, string? media = null,
                string? folder = null, int? coins = null) => r.WriteEvent("action", start + response,
                    Fields(("account", "1"), ("action", action), ("requested_at", start + request), ("target", target),
                        ("media_key", media), ("folder_id", folder), ("coins", coins)));
            Act(9, 10, "follow", target: "mid:7");
            Act(9, 10, "favorite", media: "av:8", folder: "2");
            Act(9, 10, "coin", media: "av:9", coins: 1);
            Set(r, 11, "engagement", "1/av:9", ("coins", 2), ("coined_at", start + 10));
            Act(20, 21, "like", media: "av:10");
            Set(r, 21, "engagement", "1/av:10", ("requested_at", start + 20), ("liked", 1));
            Act(10, 40, "unlike", media: "av:10");
            r.ConfirmField("engagement", "1/av:10", "liked", start + 49, start + 50);
            Act(59, 60, "unfollow", target: "mid:7");
            Set(r, 60, "folder_item", "1/2/av:8", ("present", 0));
            Set(r, 60, "follow", "1/mid:11", ("present", 0));
        });
        Write(BilibiliSchema.Schema, (r, _) =>
        {
            Set(r, 130, "follow", "1/mid:7", ("present", 1), ("followed_at", start + 120));
            Set(r, 130, "folder_item", "1/2/av:8", ("present", 1), ("favorited_at", start + 120));
        }, peer: true);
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
        Check(EventQuery.Read(store, range, ["bilibili"], ["action"], null).Any(e => e.At == start + 40 && e.Data["action"]!.ToString() == "unlike" &&
            (string?)e.Data["requested_at"] == range.Format(start + 10)),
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
    }

    private sealed record BilibiliRefs(string Watch, string Coin, string Favorite);
    private static long beforeSix => start + 350 * 60_000;
    private static long afterSix => start + 370 * 60_000;
    private static long observed => afterSix + 600_000;

    private BilibiliRefs WriteBilibili()
    {
        string watchRef = "", coinRef = "", favoriteRef = "";
        Write(BilibiliSchema.Schema, (r, stream) =>
        {
            const string key = "1/archive:7";
            void Likes(int t, int first, string ids) => r.WriteEvent("list_read", start + t,
                Fields(("account", "1"), ("list", "likes"), ("first_page", first), ("requested_at", start + t - 2), ("keys_json", ids)));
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
        return new(watchRef, coinRef, favoriteRef);
    }

    private void CheckBilibili(EventEntry[] events, BilibiliRefs refs)
    {
        var (watchRef, coinRef, favoriteRef) = refs;
        EventEntry[] Kind(string source, string kind) => events.Where(e => e.Source == source && e.Kind == kind).ToArray();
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
            Kind("bilibili", "comment").Single().Device == coins[0].Device && Kind("bilibili", "received").Single().Device == null,
            "only actions proven by local events have a device");
        Check(Kind("bilibili", "comment").Single().Data["to"]!["text"]!.ToString() == "parent" &&
            Kind("bilibili", "received").Single().Data["type"]!.ToString() == "mention", "comment and mention");
    }

    private void BilibiliMemberships()
    {
        // Two ordinary browser sessions have no sync ID. The continuation belongs to Chrome's first page.
        store = new Store(Path.Combine(temp.FullName, "memberships"));
        using (var chrome = new SegmentStreamWriter(store.Root, BilibiliSchema.Schema, "web", "chrome", config, clockUtcMs: () => start))
        using (var edge = new SegmentStreamWriter(store.Root, BilibiliSchema.Schema, "web", "edge", config, clockUtcMs: () => start))
        {
            void Page(SegmentStreamWriter writer, string account, int? request, int response, int first, string ids) =>
                writer.Run(r => r.WriteEvent("list_read", start + response, Fields(("account", account), ("list", "likes"),
                    ("first_page", first), ("requested_at", start + request), ("keys_json", ids))));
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
                Set(r, 16, "follow", "1/mid:10", ("present", 1), ("followed_at", start + 14));
                Set(r, 20, "follow", "1/mid:9", ("present", 1));
                Set(r, 20, "folder_item", "1/10/av:11", ("present", 1));
                Set(r, 20, "engagement", "1/av:12", ("liked", 1));
                return 0;
            });
            edge.Run(r =>
            {
                r.ConfirmField("follow", "1/mid:9", "present", start + 40, start + 41);
                r.ConfirmField("folder_item", "1/10/av:11", "present", start + 40, start + 41);
                r.ConfirmField("engagement", "1/av:12", "liked", start + 40, start + 41);
                return 0;
            });
        }
        Write(BilibiliSchema.Schema, (r, _) =>
        {
            Set(r, 31, "follow", "1/mid:9", ("present", 0), ("requested_at", start + 30));
            Set(r, 31, "folder_item", "1/10/av:11", ("present", 0), ("requested_at", start + 30));
            Set(r, 31, "engagement", "1/av:12", ("liked", 0), ("requested_at", start + 30));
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
    }
}
