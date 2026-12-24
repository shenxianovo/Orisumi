using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orisumi.Core;

namespace Orisumi.Query;

public static class XQuery
{
    public sealed record Person(string? Name, string? Handle);
    public sealed record Activity(string Device, string Kind, string Account, string Id, string? Text, Person Author,
        string? Type = null, string? Client = null, string? TargetId = null, string? TargetText = null, Person? TargetAuthor = null,
        long? After = null)
    {
        public string Url => $"https://x.com/i/status/{Id}";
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
        if (!facts.Wants("post") && !facts.Wants("received") && !facts.Wants("like") && !facts.Wants("bookmark")) yield break;
        var tweets = facts.Details("tweet", "author_id", "created_at", "text", "text_complete", "client", "urls_json",
            "retweet_of_id", "in_reply_to_id", "quoted_id");
        var users = facts.Details("user", "name", "handle");

        Person Author(SiteRow? tweet)
        {
            var user = tweet?.Text("author_id") is string id ? users.GetValueOrDefault(id) : null;
            return new(user?.Text("name"), user?.Text("handle"));
        }

        string? Body(SiteRow? tweet)
        {
            if (tweet?.Text("retweet_of_id") is string id && tweets.TryGetValue(id, out var original) &&
                original.Number("text_complete") != 0 && original.Text("text") != null) tweet = original;
            return Clean(tweet);
        }

        if (facts.Wants("post"))
        {
            var accounts = facts.Accounts();
            foreach (var (id, tweet) in tweets)
            {
                if (tweet.Number("created_at") is not long at || !facts.Range.Contains(at) ||
                    tweet.Text("author_id") is not string account || !accounts.Contains(account)) continue;
                var (type, targetId) = tweet.Text("retweet_of_id") is string rt ? ("repost", rt) :
                    tweet.Text("in_reply_to_id") is string reply ? ("reply", reply) :
                    tweet.Text("quoted_id") is string quote ? ("quote", quote) : ("post", null);
                var target = targetId == null ? null : tweets.GetValueOrDefault(targetId);
                yield return new(at, new(tweet.Device, "post", account, id, Body(tweet), Author(tweet), type,
                    tweet.Text("client"), targetId, Body(target), targetId == null ? null : Author(target)), tweet.Stamp);
            }
        }
        if (facts.Wants("received"))
        foreach (var (key, message) in facts.Details("inbox_message", "kind"))
        {
            var parts = key.Split('/');
            var (account, id) = (parts[0], parts[1]);
            if (!tweets.TryGetValue(id, out var tweet) || tweet.Number("created_at") is not long at || !facts.Range.Contains(at)) continue;
            var type = message.Text("kind")!;
            var target = type switch { "reply" => tweet.Text("in_reply_to_id"), "quote" => tweet.Text("quoted_id"), _ => null };
            yield return new(at, new(message.Device, "received", account, id, Body(tweet), Author(tweet), type,
                TargetId: target, TargetText: target == null ? null : Body(tweets.GetValueOrDefault(target))), message.Stamp);
        }
        if (!facts.Wants("like") && !facts.Wants("bookmark")) yield break;
        foreach (var (row, account, kind, id, after) in facts.Reactions(facts.Rows("action", "account", "action", "post_id"),
                     facts.Rows("engagement", "liked", "bookmarked")))
        {
            var tweet = tweets.GetValueOrDefault(id);
            yield return new(row.At, new(row.Device, kind, account, id, Body(tweet), Author(tweet), After: after), row.Stamp);
        }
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
