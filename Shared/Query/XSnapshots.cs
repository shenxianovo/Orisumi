using System.Text.Json;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

public static partial class XQuery
{
    public sealed record Metric(object Value, long ReadAt, FactStamp Stamp, long? ConfirmedAt = null);
    public sealed record Metrics(Dictionary<string, Metric> Values)
    {
        public long? Count(string name) => Values.GetValueOrDefault(name)?.Value as long?;
    }

    internal sealed record Snapshot(string Account, string Kind, FactStamp Stamp, long ReadAt, string? PostId = null,
        string? Text = null, Person? User = null, Metrics? Counts = null, long? ConfirmedAt = null, string? Device = null);

    // tweet is not carried. Its own stream retains proof of authorship for the next segment.
    private static Dictionary<(string Stream, string Id), string> Authors(FactDevice[] devices)
    {
        var owners = new Dictionary<(string Stream, string Id), string>();
        foreach (var stream in FactDevice.Streams(devices, "x"))
        foreach (var row in SegmentRows.Read([stream.Paths[^1]], "SELECT scope,value_json FROM _progress WHERE scope GLOB 'x-author:*'"))
            owners[(stream.Id, row.GetString(0)["x-author:".Length..])] = row.GetString(1);
        return owners;
    }

    private static Dictionary<string, Metrics> LatestMetrics(SiteFacts facts, string table)
    {
        string[] fields = table == "account_metrics" ? ["posts", "likes", "followers", "following", "media", "listed"]
            : ["like_count", "reply_count", "quote_count", "repost_count", "bookmark_count", "impression_count",
                "non_public_json", "organic_json"];
        var results = new Dictionary<string, Metrics>();
        foreach (var row in facts.Points(table, fields).OrderBy(r => r.Started).ThenBy(r => r.At))
        {
            if (!results.TryGetValue(row.Key, out var counts)) results[row.Key] = counts = new(new());
            foreach (var (name, value) in row.Fields)
            {
                if (name is "read_at" or "started_at") continue;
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
        var undo = "un" + kind;
        foreach (var row in PostActions(facts))
            if (row.Text("action") == kind || row.Text("action") == undo)
                yield return new(row, row.Text("account")!, kind, row.Text("post_id")!, row.Text("action") == kind, Action: true);
        foreach (var row in facts.Points("engagement", flag))
        {
            if (row.Number(flag) is not long value) continue;
            var key = row.Key.Split('/');
            yield return new(row, key[0], kind, key[1], value == 1);
        }
        foreach (var row in facts.Rows("list_read", "account", "list", "post_ids", "started_at"))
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
        foreach (var row in facts.Rows("action", "account", "action", "user_id", "started_at"))
            if (row.Text("action") is "follow" or "unfollow" && row.Text("user_id") is string user)
                yield return new(row, row.Text("account")!, "follow", user, row.Text("action") == "follow", Action: true);
        foreach (var row in facts.Rows("people_read", "account", "list", "user_ids", "started_at"))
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

    private sealed class Active(SiteRow first)
    {
        private readonly Dictionary<string, FactStamp> observations = [];
        private long? actionAt;
        internal long PeriodAt => actionAt ?? First.At;
        internal SiteRow First { get; private set; } = first;
        internal string? Device { get; private set; }
        internal long? ConfirmedAt { get; private set; }
        internal FactStamp Stamp => First.Stamp.WithObservations(observations.Values);

        internal void Observe(SiteRow row)
        {
            if (row.Confirmation || row.ReadAt != First.ReadAt)
                ConfirmedAt = Math.Max(ConfirmedAt ?? First.ReadAt, row.ReadAt);
            if (row.ReadAt < First.ReadAt) First = row;
            if (row.Device != null) (Device, actionAt) = (row.Device, row.At);
            var stream = row.Stamp.Ref.Stream;
            if (!observations.TryGetValue(stream, out var prior) || row.At < prior.At ||
                row.At == prior.At && string.CompareOrdinal(row.Stamp.Ref.ToString(), prior.Ref.ToString()) < 0)
                observations[stream] = row.Stamp;
        }
    }

    // Request order decides which period is active. Response order determines when it was first seen.
    private static Dictionary<(string Account, string Id), Active> Current(IEnumerable<SiteFacts.Signal> signals)
    {
        var active = new Dictionary<(string Account, string Id), Active>();
        foreach (var signal in SiteFacts.Ordered(signals))
        {
            var key = (signal.Account, signal.Id);
            if (!signal.Present) { active.Remove(key); continue; }
            if (!active.TryGetValue(key, out var item) || signal.Action && item.PeriodAt != signal.Row.At)
                active[key] = item = new(signal.Row);
            item.Observe(signal.Row);
        }
        return active;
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
            foreach (var ((from, to), edge) in Current(Follows(facts)))
            {
                var (account, user) = list == "followers" ? (to, from) : (from, to);
                if (accounts.Contains(account))
                    yield return new(account, kind, edge.Stamp, edge.First.ReadAt, User: Lookup(users, user), ConfirmedAt: edge.ConfirmedAt, Device: edge.Device);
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
            foreach (var ((account, id), item) in Current(PostSignals(facts, list, kind)))
            {
                var tweet = tweets.GetValueOrDefault(id);
                if (tweet?.Text("retweet_of_id") != null) continue;
                yield return new(account, kind, item.Stamp, item.First.ReadAt, id, BodyOf(tweets, tweet),
                    Lookup(users, tweet?.Text("author_id")), ConfirmedAt: item.ConfirmedAt, Device: item.Device);
            }
            yield break;
        }
        var profile = list == "account";
        Dictionary<(string Stream, string Id), string>? owners = null;
        foreach (var (key, metrics) in LatestMetrics(facts, profile ? "account_metrics" : "post_metrics"))
        {
            if (metrics.Values.Count == 0) continue;
            var latest = metrics.Values.Values.MaxBy(m => m.ConfirmedAt ?? m.ReadAt)!;
            var tweet = profile ? null : tweets.GetValueOrDefault(key);
            var owner = profile ? key : tweet?.Text("author_id");
            var stamp = latest.Stamp.WithObservations(metrics.Values.Values.Select(v => v.Stamp));
            if (owner == null)
            {
                owners ??= Authors(devices);
                owner = stamp.Observations.Select(s => owners.GetValueOrDefault((s.Ref.Stream, key))).FirstOrDefault(id => id != null);
                if (owner == null) continue;
            }
            yield return new(owner, list, stamp, latest.ReadAt, profile ? null : key,
                BodyOf(tweets, tweet), Lookup(users, owner), metrics, latest.ConfirmedAt);
        }
    }
}
