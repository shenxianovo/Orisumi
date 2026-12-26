using System.Text.Json;
using Orisumi.Core;

namespace Orisumi.Query;

// Observations without an action time stay out of the activity timeline.
public static partial class XQuery
{
    public sealed record Metric(object Value, long ReadAt, FactStamp Stamp);
    public sealed record Metrics(Dictionary<string, Metric> Values)
    {
        public long? Count(string name) => Values.GetValueOrDefault(name)?.Value as long?;
    }

    internal sealed record Snapshot(string Account, string Kind, FactStamp Stamp, long ReadAt, string? PostId = null,
        string? Text = null, Person? User = null, Metrics? Counts = null);

    private static long ReadAt(SiteRow row) => row.Number("read_at") ?? row.At;

    private static Dictionary<string, Metrics> LatestMetrics(SiteFacts facts, string table)
    {
        string[] fields = table == "account_metrics" ? ["posts", "likes", "followers", "following", "media", "listed"]
            : ["like_count", "reply_count", "quote_count", "repost_count", "bookmark_count", "impression_count",
                "non_public_json", "organic_json"];
        var results = new Dictionary<string, Metrics>();
        // A later observation can change a single counter. Its time applies to that patch only.
        foreach (var row in facts.Rows(table, [.. fields, "read_at"]).OrderBy(ReadAt))
        {
            if (!results.TryGetValue(row.Key, out var counts)) results[row.Key] = counts = new(new());
            foreach (var (name, value) in row.Fields)
            {
                if (name == "read_at") continue;
                if (value == null) counts.Values.Remove(name);
                else counts.Values[name] = new(value, ReadAt(row), row.Stamp);
            }
        }
        return results;
    }

    // An action or a list can confirm a locally unchanged value after a different
    // device observed the opposite. A late response must not undo a newer action.
    private static IEnumerable<(string Key, SiteRow Row, bool Present, long At)> FollowObservations(SiteFacts facts)
    {
        var lastStarted = new Dictionary<(string Stream, string Key), long>();
        foreach (var row in facts.Rows("follow", "started_at", "read_at", "present"))
        {
            var id = (row.Stamp.Ref.Stream, row.Key);
            long? started = row.Number("started_at");
            if (started is long s) lastStarted[id] = s;
            else if (row.Number("read_at") == null && lastStarted.TryGetValue(id, out var prior)) started = prior;
            yield return (row.Key, row, row.Number("present") != 0, started ?? ReadAt(row));
        }
        foreach (var row in facts.Rows("action", "account", "action", "user_id", "started_at"))
            if (row.Text("action") is "follow" or "unfollow" && row.Text("user_id") is string user)
                yield return (row.Text("account") + "/" + user, row, row.Text("action") == "follow", row.Number("started_at") ?? row.At);
        foreach (var row in facts.Rows("people_read", "account", "list", "user_ids", "started_at"))
        {
            if (row.Text("list") is not ("following" or "followers" or "verified_followers")) continue;
            using var users = JsonDocument.Parse(row.Text("user_ids")!);
            var account = row.Text("account");
            foreach (var item in users.RootElement.EnumerateArray())
            {
                var user = item.GetString();
                if (account == user) continue;
                var key = row.Text("list") == "following" ? account + "/" + user : user + "/" + account;
                yield return (key, row, true, row.Number("started_at") ?? row.At);
            }
        }
    }

    internal static IEnumerable<Snapshot> Snapshots(Store store, string list)
    {
        var devices = FactDevice.Read(store, ["x"]).ToArray();
        if (devices.Length == 0) yield break;
        var facts = new SiteFacts("x", devices, new(TimeZoneInfo.Utc, long.MinValue, long.MaxValue));
        var users = Users(facts);
        if (list is "followers" or "following")
        {
            var accounts = facts.Accounts();
            // Older exports only have positive edges. Newer sparse rows can explicitly reverse them.
            var edges = new Dictionary<string, SiteRow>();
            foreach (var (key, row, present, _) in FollowObservations(facts).OrderBy(e => e.At))
            {
                if (!present) edges.Remove(key);
                else edges.TryAdd(key, row);
            }
            foreach (var (key, row) in edges)
            {
                var ids = key.Split('/');
                var (account, user) = list == "followers" ? (ids[1], ids[0]) : (ids[0], ids[1]);
                if (accounts.Contains(account)) yield return new(account, list, row.Stamp, ReadAt(row), User: Lookup(users, user));
            }
            yield break;
        }

        var tweets = Tweets(facts);
        if (list == "reactions")
        {
            var seen = new HashSet<string>();
            foreach (var row in facts.Rows("post_reaction", "read_at").OrderBy(ReadAt))
            {
                if (!seen.Add(row.Key)) continue;
                var parts = row.Key.Split('/');
                var (account, id, kind, user) = (parts[0], parts[1], parts[2], parts[3]);
                if (account == user) continue;
                yield return new(account, kind, row.Stamp, ReadAt(row), id, BodyOf(tweets, tweets.GetValueOrDefault(id)), Lookup(users, user));
            }
            yield break;
        }
        if (list is "likes" or "bookmarks")
        {
            var (flag, kind) = list == "likes" ? ("liked", "like") : ("bookmarked", "bookmark");
            var active = new Dictionary<string, SiteRow>();
            foreach (var row in facts.Rows("engagement", flag).OrderBy(r => r.At))
            {
                if (row.Number(flag) == 1) active.TryAdd(row.Key, row);
                if (row.Number(flag) == 0) active.Remove(row.Key);
            }
            foreach (var row in active.Values)
            {
                var parts = row.Key.Split('/');
                var tweet = tweets.GetValueOrDefault(parts[1]);
                // Some older pages repeated the original's flags on the wrapper.
                if (tweet?.Text("retweet_of_id") != null) continue;
                yield return new(parts[0], kind, row.Stamp, ReadAt(row), parts[1], BodyOf(tweets, tweet), Lookup(users, tweet?.Text("author_id")));
            }
            yield break;
        }
        var profile = list == "account";
        foreach (var (key, metrics) in LatestMetrics(facts, profile ? "account_metrics" : "post_metrics"))
        {
            if (metrics.Values.Count == 0) continue;
            var latest = metrics.Values.Values.MaxBy(m => m.ReadAt)!;
            var tweet = profile ? null : tweets.GetValueOrDefault(key);
            var owner = profile ? key : tweet?.Text("author_id");
            if (owner == null) continue;
            yield return new(owner, list, latest.Stamp, latest.ReadAt,
                profile ? null : key, BodyOf(tweets, tweet), Lookup(users, owner), metrics);
        }
    }
}
