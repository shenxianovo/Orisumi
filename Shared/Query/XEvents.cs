using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orisumi.Query;

internal static class XEvents
{
    internal static void Read(SiteFacts facts)
    {
        if (!facts.Wants("post") && !facts.Wants("received") && !facts.Wants("like") && !facts.Wants("bookmark")) return;
        var tweets = facts.Details("tweet", "author_id", "created_at", "text", "text_complete", "client", "urls_json",
            "retweet_of_id", "in_reply_to_id", "quoted_id");
        var users = facts.Details("user", "name", "handle");

        SiteRow? Author(SiteRow? tweet) => tweet?.Text("author_id") is string id ? users.GetValueOrDefault(id) : null;
        JsonObject Person(SiteRow? tweet)
        {
            var user = Author(tweet);
            return new() { ["name"] = user?.Text("name"), ["handle"] = user?.Text("handle") };
        }

        string? Body(SiteRow? tweet)
        {
            if (tweet?.Text("retweet_of_id") is string id && tweets.TryGetValue(id, out var original) &&
                original.Number("text_complete") != 0 && original.Text("text") != null) tweet = original;
            return Clean(tweet);
        }

        static JsonObject Post(string account, string id, string? text) => new()
        {
            ["account"] = account, ["id"] = id, ["url"] = $"https://x.com/i/status/{id}", ["text"] = text
        };

        string Summary(string? text, string type, SiteRow? target)
        {
            if (!string.IsNullOrWhiteSpace(text)) return text;
            var author = Author(target);
            return (author?.Text("name") ?? author?.Text("handle")) is string name ? $"{type} · {name}" : type;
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
                var text = Body(tweet);
                var data = Post(account, id, text);
                data["client"] = tweet.Text("client");
                data["type"] = type;
                SiteRow? target = null;
                if (targetId != null)
                {
                    target = tweets.GetValueOrDefault(targetId);
                    var to = Person(target);
                    to["id"] = targetId;
                    to["text"] = Body(target);
                    data["to"] = to;
                }
                tweet.Add("post", at, Summary(text, type, target), data);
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
            var text = Body(tweet);
            var data = Post(account, id, text);
            data["from"] = Person(tweet);
            data["type"] = type;
            data["post"] = target == null ? null : new JsonObject
            {
                ["id"] = target, ["text"] = Body(tweets.GetValueOrDefault(target))
            };
            message.Add("received", at, Summary(text, type, tweet), data);
        }
        if (!facts.Wants("like") && !facts.Wants("bookmark")) return;
        foreach (var (row, account, kind, id, after) in facts.Reactions(facts.Rows("action", "account", "action", "post_id"),
                     facts.Rows("engagement", "liked", "bookmarked")))
        {
            var tweet = tweets.GetValueOrDefault(id);
            var text = Body(tweet);
            var data = Post(account, id, text);
            data["author"] = Person(tweet);
            if (after != null) data["after"] = facts.Range.Format(after.Value);
            row.Add(kind, row.At, Summary(text, kind, tweet), data);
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
