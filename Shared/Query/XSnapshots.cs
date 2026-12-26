using System.Text.Json;
using Orisumi.Capture.Segments;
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

    private static Dictionary<(string Account, string Id), SiteRow> ActivePosts(SiteFacts facts, string list, string kind)
    {
        var flag = list == "likes" ? "liked" : "bookmarked";
        var undo = "un" + kind;
        var actions = PostActions(facts).Where(r => r.Text("action") == kind || r.Text("action") == undo);
        var flags = Engagements(facts, flag).Where(r => r.Number(flag) != null);
        var pages = facts.Rows("list_read", "account", "list", "post_ids", "started_at").Where(r => r.Text("list") == list);
        var active = new Dictionary<(string Account, string Id), SiteRow>();
        void Observe((string Account, string Id) key, SiteRow row, bool present)
        {
            if (!present) active.Remove(key);
            else if (!active.TryGetValue(key, out var first) || ReadAt(row) < ReadAt(first)) active[key] = row;
        }

        // Sort a whole page as one observation. Its IDs need only live until the page is folded.
        foreach (var row in actions.Concat(flags).Concat(pages).OrderBy(r => r.Started))
        {
            if (row.Text("post_ids") is string json)
            {
                var account = row.Text("account")!;
                using var ids = JsonDocument.Parse(json);
                foreach (var item in ids.RootElement.EnumerateArray())
                    Observe((account, item.GetString()!), row, true);
            }
            else if (row.Text("action") is string action)
                Observe((row.Text("account")!, row.Text("post_id")!), row, action == kind);
            else
            {
                var key = row.Key.Split('/');
                Observe((key[0], key[1]), row, row.Number(flag) == 1);
            }
        }
        return active;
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
            var kind = list == "followers" ? "follower" : "following";
            var observations = devices.SelectMany(d => d.Sources["x"]).SelectMany(s => XFollowObservation.Read(s.Id, s.Paths));
            var edges = new Dictionary<string, XFollowObservation>();
            foreach (var row in observations.OrderBy(r => r.Started))
            {
                if (!row.Present) edges.Remove(row.Key);
                else if (!edges.TryGetValue(row.Key, out var first) || row.ReadAt < first.ReadAt) edges[row.Key] = row;
            }
            foreach (var (key, row) in edges)
            {
                var ids = key.Split('/');
                var (account, user) = list == "followers" ? (ids[1], ids[0]) : (ids[0], ids[1]);
                if (accounts.Contains(account))
                    yield return new(account, kind, new(row.At, new("x", row.Stream, row.Seq)), row.ReadAt, User: Lookup(users, user));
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
            var kind = list == "likes" ? "like" : "bookmark";
            foreach (var ((account, id), row) in ActivePosts(facts, list, kind))
            {
                var tweet = tweets.GetValueOrDefault(id);
                // Some older pages repeated the original's flags on the wrapper.
                if (tweet?.Text("retweet_of_id") != null) continue;
                yield return new(account, kind, row.Stamp, ReadAt(row), id, BodyOf(tweets, tweet), Lookup(users, tweet?.Text("author_id")));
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
