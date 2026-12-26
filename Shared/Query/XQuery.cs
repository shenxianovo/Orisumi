using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orisumi.Core;

namespace Orisumi.Query;

public static partial class XQuery
{
    public sealed record Person(string? Name, string? Handle, string? UserId = null, string? AvatarUrl = null);
    public sealed record Activity(string Device, string Kind, string Account, string Id, string? Text, Person Author,
        string? Type = null, string? Client = null, string? TargetId = null, string? TargetText = null, Person? TargetAuthor = null,
        long? After = null, Metrics? Latest = null, string? ReplyUserId = null, string? QuotedId = null,
        string? Mentions = null, string? Media = null)
    {
        public string Url => Kind is "follow" or "unfollow" ? $"https://x.com/i/user/{Id}" : $"https://x.com/i/status/{Id}";
        public string Summary
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Text)) return EventText.Summary(Text);
                var person = Kind == "post" ? TargetAuthor : Author;
                var type = Type ?? Kind;
                return EventText.Summary((person?.Name ?? person?.Handle) is string name ? $"{type} · {name}" : type);
            }
        }
    }

    public static IEnumerable<Event<Activity>> Read(Store store, QueryRange range) =>
        SiteFacts.Read<Activity>(store, range, "x", Read);

    internal static IEnumerable<Event<Activity>> Read(SiteFacts facts)
    {
        if (!new[] { "post", "received", "like", "bookmark", "follow", "unfollow" }.Any(facts.Wants)) yield break;
        var users = Users(facts);
        if (facts.Wants("follow") || facts.Wants("unfollow"))
        foreach (var row in facts.Rows("action", "account", "action", "user_id"))
        {
            if (!facts.Range.Contains(row.At) || row.Text("action") is not ("follow" or "unfollow") ||
                row.Text("user_id") is not string id || !facts.Wants(row.Text("action")!)) continue;
            yield return new(row.At, new(row.Device, row.Text("action")!, row.Text("account")!, id, null,
                Lookup(users, id)), row.Stamp);
        }
        if (!facts.Wants("post") && !facts.Wants("received") && !facts.Wants("like") && !facts.Wants("bookmark")) yield break;
        var tweets = Tweets(facts);
        Person Author(SiteRow? tweet) => Lookup(users, tweet?.Text("author_id"));
        string? Body(SiteRow? tweet) => BodyOf(tweets, tweet);

        if (facts.Wants("post"))
        {
            var accounts = facts.Accounts();
            var metrics = LatestMetrics(facts, "post_metrics");
            foreach (var (id, tweet) in tweets)
            {
                if (tweet.Number("created_at") is not long at || !facts.Range.Contains(at) ||
                    tweet.Text("author_id") is not string account || !accounts.Contains(account)) continue;
                var (type, targetId) = tweet.Text("retweet_of_id") is string rt ? ("repost", rt) :
                    tweet.Text("in_reply_to_id") != null || tweet.Text("in_reply_to_user_id") != null ? ("reply", tweet.Text("in_reply_to_id")) :
                    tweet.Text("quoted_id") is string quote ? ("quote", quote) : ("post", null);
                var target = targetId == null ? null : tweets.GetValueOrDefault(targetId);
                yield return new(at, new(tweet.Device, "post", account, id, Body(tweet), Author(tweet), type,
                    tweet.Text("client"), targetId, Body(target), type == "reply" ?
                        Lookup(users, target?.Text("author_id") ?? tweet.Text("in_reply_to_user_id")) : targetId == null ? null : Author(target),
                    Latest: metrics.GetValueOrDefault(id), ReplyUserId: tweet.Text("in_reply_to_user_id"),
                    QuotedId: tweet.Text("quoted_id"), Mentions: tweet.Text("mentions_json"), Media: tweet.Text("media_json")), tweet.Stamp);
            }
        }
        if (facts.Wants("received"))
        foreach (var group in facts.Rows("inbox_message", "kind").GroupBy(r => r.Key))
        {
            // A shorter response can omit the parent or quote and only repeat the @mention.
            // Keep the first observation of the most specific relationship, including its ref.
            var message = group.OrderBy(r => r.At).MaxBy(r => r.Text("kind") switch
                { "reply" => 2, "quote" => 1, _ => 0 })!;
            var parts = group.Key.Split('/');
            var (account, id) = (parts[0], parts[1]);
            if (!tweets.TryGetValue(id, out var tweet) || tweet.Number("created_at") is not long at || !facts.Range.Contains(at) ||
                tweet.Text("author_id") == account || tweet.Text("retweet_of_id") != null) continue;
            var type = message.Text("kind")!;
            var target = type switch { "reply" => tweet.Text("in_reply_to_id"), "quote" => tweet.Text("quoted_id"), _ => null };
            yield return new(at, new(message.Device, "received", account, id, Body(tweet), Author(tweet), type,
                TargetId: target, TargetText: target == null ? null : Body(tweets.GetValueOrDefault(target)),
                ReplyUserId: tweet.Text("in_reply_to_user_id"), QuotedId: tweet.Text("quoted_id"),
                Mentions: tweet.Text("mentions_json"), Media: tweet.Text("media_json")), message.Stamp);
        }
        if (!facts.Wants("like") && !facts.Wants("bookmark")) yield break;
        foreach (var (row, account, kind, id, after) in facts.Reactions(PostActions(facts), Engagements(facts, "liked", "bookmarked")))
        {
            var tweet = tweets.GetValueOrDefault(id);
            yield return new(row.At, new(row.Device, kind, account, id, Body(tweet), Author(tweet), After: after), row.Stamp);
        }
    }

    private static IEnumerable<SiteRow> PostActions(SiteFacts facts) =>
        facts.Rows("action", "account", "action", "post_id", "started_at");

    // Resolve sparse patches in stream order. An explicitly unknown start breaks inheritance.
    private static IEnumerable<SiteRow> Engagements(SiteFacts facts, params string[] flags)
    {
        var starts = new Dictionary<(string Stream, string Key), long>();
        foreach (var row in facts.Rows("engagement", [.. flags, "started_at"]))
        {
            var id = (row.Stamp.Ref.Stream, row.Key);
            if (row.Number("started_at") is long started) starts[id] = started;
            else if (row.Fields.ContainsKey("started_at")) starts.Remove(id);
            else if (starts.TryGetValue(id, out var prior)) row.Fields["started_at"] = prior;
            yield return row;
        }
    }

    private static Dictionary<string, SiteRow> Users(SiteFacts facts) => facts.Details("user", "name", "handle", "avatar_url");

    private static Person Lookup(Dictionary<string, SiteRow> users, string? id)
    {
        var user = id == null ? null : users.GetValueOrDefault(id);
        return new(user?.Text("name"), user?.Text("handle"), id, user?.Text("avatar_url"));
    }

    private static Dictionary<string, SiteRow> Tweets(SiteFacts facts) => facts.Details("tweet", "author_id", "created_at",
        "text", "text_complete", "client", "urls_json", "retweet_of_id", "in_reply_to_id", "quoted_id",
        "in_reply_to_user_id", "mentions_json", "article_title", "article_text", "media_json");

    private static string? BodyOf(Dictionary<string, SiteRow> tweets, SiteRow? tweet)
    {
        if (tweet?.Text("retweet_of_id") is string id && tweets.TryGetValue(id, out var original) &&
            original.Number("text_complete") != 0 && original.Text("text") != null) tweet = original;
        var body = Clean(tweet);
        var article = tweet?.Text("article_text");
        if (string.IsNullOrWhiteSpace(article)) return body;
        return string.Join("\n", new[] { body, tweet?.Text("article_title"), article }
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
    }

    private static string? Clean(SiteRow? tweet)
    {
        if (tweet?.Text("text") is not string raw) return null;
        var text = WebUtility.HtmlDecode(raw).Trim();
        if (tweet.Text("retweet_of_id") != null) text = Regex.Replace(text, @"^RT @[a-zA-Z0-9_]+:\s*", "");
        if (tweet.Text("in_reply_to_id") != null) text = Regex.Replace(text, @"^(@[a-zA-Z0-9_]+(\s+|$))+", "");
        if (!text.Contains("https://t.co/", StringComparison.Ordinal)) return text;
        // X preserves the order of expanded links but omits media from the URL array.
        using var urls = JsonDocument.Parse(tweet.Text("urls_json") ?? "[]");
        var expanded = urls.RootElement.EnumerateArray();
        text = Regex.Replace(text, @"https://t\.co/[a-zA-Z0-9]+", m => expanded.MoveNext() ? expanded.Current.GetString()! : m.Value);
        return Regex.Replace(text, @"(\s*https://t\.co/[a-zA-Z0-9]+)+$", "").TrimEnd();
    }
}
