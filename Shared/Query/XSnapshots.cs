using System.Text.Json;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

public static partial class XQuery
{
    public sealed record Metric(object Value, long ReadAt, FactStamp Stamp, long? ConfirmedAt = null);
    public sealed record Metrics(Dictionary<string, Metric> Values)
    {
        internal string? Account { get; set; }
        public long? Count(string name) => Values.GetValueOrDefault(name)?.Value as long?;
    }

    internal sealed record Snapshot(string Account, string Kind, FactStamp Stamp, long ReadAt, string? PostId = null,
        string? Text = null, Person? User = null, Metrics? Counts = null, long? ConfirmedAt = null, string? Device = null);

    private static Dictionary<string, Metrics> LatestMetrics(SiteFacts facts, string table)
    {
        string[] fields = table == "account_metrics" ? ["posts", "likes", "followers", "following", "media", "listed"]
            : ["account", "like_count", "reply_count", "quote_count", "repost_count", "bookmark_count", "impression_count",
                "non_public_json", "organic_json"];
        var results = new Dictionary<string, Metrics>();
        foreach (var row in facts.Points(table, fields).OrderBy(r => r.Order))
        {
            if (!results.TryGetValue(row.Key, out var counts)) results[row.Key] = counts = new(new());
            foreach (var (name, value) in row.Fields)
            {
                if (name == "account") { counts.Account = value as string; continue; }
                if (name is "read_at" or FieldObservation.RequestedAtColumn) continue;
                if (value == null) counts.Values.Remove(name);
                else if (counts.Values.TryGetValue(name, out var old) && Equals(old.Value, value))
                {
                    var stamp = row.ReadAt < old.ReadAt ? row.Stamp : old.Stamp;
                    counts.Values[name] = new(value, Math.Min(old.ReadAt, row.ReadAt),
                        stamp.WithObservations([old.Stamp, row.Stamp]), Math.Max(old.ConfirmedAt ?? old.ReadAt, row.ReadAt));
                }
                else counts.Values[name] = new(value, row.ReadAt, row.Stamp, row.Confirmation ? row.ReadAt : null);
            }
        }
        return results;
    }

    private static IEnumerable<SiteFacts.Signal> PostSignals(SiteFacts facts, string list, string kind)
    {
        var flag = list == "likes" ? "liked" : "bookmarked";
        foreach (var signal in facts.Signals(PostActions(facts), facts.Points("engagement", flag)))
            if (signal.Kind == kind) yield return signal;
        // A single list page confirms membership even when it cannot date the action.
        foreach (var row in facts.Rows("list_read", "account", "list", "post_ids", FieldObservation.RequestedAtColumn))
        {
            if (row.Text("list") != list) continue;
            using var ids = JsonDocument.Parse(row.Text("post_ids")!);
            foreach (var item in ids.RootElement.EnumerateArray())
                yield return new(row, row.Text("account")!, kind, item.GetString()!, true);
        }
    }

    private static IEnumerable<SiteFacts.Signal> Follows(SiteFacts facts)
    {
        foreach (var row in facts.Points("follow", "present"))
        {
            // Exported follows without a flag are positive by definition.
            if (row.Number("present") == null && row.Number("read_at") == null) continue;
            var key = row.Key.Split('/');
            yield return new(row, key[0], "follow", key[1], row.Number("present") != 0);
        }
        foreach (var row in facts.Rows("action", "account", "action", "user_id", FieldObservation.RequestedAtColumn))
            if (row.Text("action") is "follow" or "unfollow" && row.Text("user_id") is string user)
                yield return new(row, row.Text("account")!, "follow", user, row.Text("action") == "follow", Action: true);
        foreach (var row in facts.Rows("people_read", "account", "list", "user_ids", FieldObservation.RequestedAtColumn))
        {
            if (row.Text("list") is not ("following" or "followers" or "verified_followers")) continue;
            var account = row.Text("account")!;
            using var ids = JsonDocument.Parse(row.Text("user_ids")!);
            foreach (var item in ids.RootElement.EnumerateArray())
            {
                var user = item.GetString()!;
                if (user == account) continue;
                var (from, to) = row.Text("list") == "following" ? (account, user) : (user, account);
                yield return new(row, from, "follow", to, true);
            }
        }
    }

    internal static IEnumerable<Snapshot> Snapshots(Store store, string list) =>
        Snapshots(FactDevice.Read(store, ["x"]).ToArray(), list);

    internal static IEnumerable<Snapshot> Snapshots(FactDevice[] devices, string list)
    {
        if (devices.Length == 0) yield break;
        var facts = new SiteFacts("x", devices, new(TimeZoneInfo.Utc, long.MinValue, long.MaxValue));
        var users = Users(facts);
        if (list is "followers" or "following")
        {
            var accounts = facts.Accounts();
            var kind = list == "followers" ? "follower" : "following";
            foreach (var (from, to, edge, confirmed) in SiteFacts.Current(Follows(facts)))
            {
                var (account, user) = list == "followers" ? (to, from) : (from, to);
                if (accounts.Contains(account))
                    yield return new(account, kind, edge.Stamp, edge.ReadAt, User: Lookup(users, user), ConfirmedAt: confirmed, Device: edge.Device);
            }
            yield break;
        }

        var tweets = Tweets(facts);
        if (list == "reactions")
        {
            foreach (var group in facts.Points("post_reaction", "kind").GroupBy(r => r.Key))
            {
                var row = group.MinBy(x => x.ReadAt)!;
                var parts = row.Key.Split('/');
                var (account, id, kind, user) = (parts[0], parts[1], parts[2], parts[3]);
                if (account == user) continue;
                var last = group.Max(r => r.ReadAt);
                yield return new(account, kind, row.Stamp.WithObservations(group.Select(x => x.Stamp)), row.ReadAt, id,
                    BodyOf(tweets, tweets.GetValueOrDefault(id)), Lookup(users, user), ConfirmedAt: last > row.ReadAt ? last : null);
            }
            yield break;
        }
        if (list is "likes" or "bookmarks")
        {
            var kind = list == "likes" ? "like" : "bookmark";
            foreach (var (account, id, item, confirmed) in SiteFacts.Current(PostSignals(facts, list, kind)))
            {
                var tweet = tweets.GetValueOrDefault(id);
                if (tweet?.Text("retweet_of_id") != null) continue;
                yield return new(account, kind, item.Stamp, item.ReadAt, id, BodyOf(tweets, tweet),
                    Lookup(users, tweet?.Text("author_id")), ConfirmedAt: confirmed, Device: item.Device);
            }
            yield break;
        }
        var profile = list == "account";
        foreach (var (key, metrics) in LatestMetrics(facts, profile ? "account_metrics" : "post_metrics"))
        {
            if (metrics.Values.Count == 0) continue;
            var latest = metrics.Values.Values.MaxBy(m => m.ConfirmedAt ?? m.ReadAt)!;
            var tweet = profile ? null : tweets.GetValueOrDefault(key);
            var owner = profile ? key : tweet?.Text("author_id") ?? metrics.Account;
            if (owner == null) continue;
            var stamp = latest.Stamp.WithObservations(metrics.Values.Values.Select(v => v.Stamp));
            yield return new(owner, list, stamp, latest.ReadAt, profile ? null : key,
                BodyOf(tweets, tweet), Lookup(users, owner), metrics, latest.ConfirmedAt);
        }
    }
}
