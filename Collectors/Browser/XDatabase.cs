using System.Text;
using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;
using static Orisumi.Collectors.Browser.SiteData;
using Observation = Orisumi.Collectors.Browser.BrowserDatabase.Observation;
using Fields = System.Collections.Generic.Dictionary<string, object?>;

namespace Orisumi.Collectors.Browser;

internal static class XDatabase
{
    private static bool IsHandle(string? value)
        => value is { Length: > 0 and <= 15 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    private static bool Https(string? value) => value != null && value.StartsWith("https://", StringComparison.Ordinal)
        && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0;

    internal sealed class Context(Store store, string stream)
    {
        // Direct links to audience lists can refer to an imported post from a closed local segment.
        private readonly Lazy<Dictionary<string, string>> archived = new(() =>
            SegmentFolder.FoldLatest(store.LatestSegments("facts", "x", stream).SkipLast(1).Select(s => s.Path).ToArray(), "tweet")
                .Where(p => p.Value.Values.GetValueOrDefault("author_id") is string &&
                            p.Value.Values.GetValueOrDefault("retweet_of_id") == null)
                .ToDictionary(p => p.Key, p => (string)p.Value.Values["author_id"]!));
        internal string? ArchivedAuthor(string post) => archived.Value.GetValueOrDefault(post);

        // A title can be in a recent list and its body in an earlier import. Tweets
        // do not carry into the next segment, and different accounts share them.
        internal string[] MissingArticles(string account)
        {
            var paths = store.LatestSegments("facts", "x", stream).Select(s => s.Path).ToArray();
            var tweets = SegmentFolder.FoldLatest(paths, "tweet");
            var missing = tweets.Where(p => p.Value.Values.GetValueOrDefault("article_title") is string { Length: > 0 } &&
                string.IsNullOrWhiteSpace(p.Value.Values.GetValueOrDefault("article_text") as string) &&
                IsId(p.Key)).Select(p => p.Key).ToHashSet();
            if (missing.Count == 0) return [];

            var roots = new HashSet<string>();
            foreach (var kind in new[] { "engagement", "folder_item", "inbox_message" })
                foreach (var key in SegmentFolder.FoldLatest(paths, kind).Keys)
                    if (key.StartsWith(account + "/", StringComparison.Ordinal))
                        roots.Add(key[(key.LastIndexOf('/') + 1)..]);
            foreach (var (id, tweet) in tweets)
                if (tweet.Values.GetValueOrDefault("author_id") as string == account) roots.Add(id);
            var related = new HashSet<string>(roots);
            foreach (var id in roots)
                if (tweets.TryGetValue(id, out var tweet))
                    foreach (var field in References)
                        if (tweet.Values.GetValueOrDefault(field) is string target) related.Add(target);
            return missing.Where(related.Contains).OrderByDescending(id => id.Length).ThenByDescending(id => id, StringComparer.Ordinal).ToArray();
        }

        // Tracks latest request timestamps for skipped unknown negative observations within this connection
        // without bloating SQLite _progress for every stranger seen on the timeline.
        internal Dictionary<string, FieldObservation> RecentNegativeFollows { get; } = new(StringComparer.Ordinal);
        internal Dictionary<(string Key, string Flag), FieldObservation> RecentNegativeEngagements { get; } = new();
    }

    private static bool OwnPost(Observation o, string account, string post, Context? context)
    {
        var owner = o.Round.GetState("post_metrics", post)?.Values.GetValueOrDefault("account") as string
            ?? o.Round.GetProgress("x-author:" + post);
        if (owner != null) return owner == account;
        var current = o.Round.GetState("tweet", post)?.Values;
        if (current?.GetValueOrDefault("retweet_of_id") != null) return false;
        var author = current?.GetValueOrDefault("author_id") as string ?? context?.ArchivedAuthor(post);
        return author == account;
    }

    internal static Action<Observation> Prepare(string kind, JsonElement data, Context? context = null)
    {
        var capture = PrepareDelivery(kind, data, context);
        var schema = data.Has("schema") ? SiteSignals.Signal(data.Field("schema"), Schema, "graphql") : null;
        var issues = data.Has("issues") ? SiteSignals.Signal(data.Field("issues"), items =>
        {
            var diagnostics = items.Elements().Select(Diagnostic).ToArray();
            return o => { foreach (var issue in diagnostics) issue(o); };
        }, "graphql") : null;
        return o =>
        {
            schema?.Invoke(o);
            issues?.Invoke(o);
            capture(o);
        };
    }

    private static Action<Observation> Schema(JsonElement schema)
    {
        var operation = schema.Text("operation");
        if (!DriftProbe.IsName(operation)) throw Invalid("operation");
        (string Path, string Value, JsonElement Shape) Parse(JsonElement item)
        {
            var path = item.Text("path");
            var value = item.Text("value");
            if (path is not ("operation" or "__typename") || !DriftProbe.IsName(value) || path == "operation" && value != operation)
                throw Invalid("schema");
            return (path, value!, SiteSignals.Shape(item));
        }
        var variants = Array(schema, "variants").Select(Parse).ToArray();
        return o =>
        {
            var drift = new DriftProbe(o.Round, operation!, observedAt: o.Time);
            foreach (var (path, value, shape) in variants) drift.Variant(path, value, shape);
        };
    }

    private static Action<Observation> PrepareDelivery(string kind, JsonElement data, Context? context)
    {
        if (kind == "sync") return SiteData.Sync(data, XSchema.SyncResults);
        if (kind == "schema" && data.Has("schema")) return _ => { };
        if (kind == "diagnostic")
            return data.Field("evidence") is { ValueKind: JsonValueKind.String } evidence && evidence.ValueEquals("schema_broken")
                ? SiteSignals.Signal(data, Diagnostic, "graphql") : Diagnostic(data);
        var account = Id(data, "account");
        var viewer = User.Parse(data.Field("viewer"));
        if (viewer.Id != account) throw Invalid("viewer");
        long started = Number(data, "startedAt");
        Action<Observation> capture = kind switch
        {
            "page" => Page(data, account, started, context),
            "action" => ActionEvent(data, account, started, context),
            "folders" => Folders(data, account, started),
            "list_read" => ListRead(data, account, started, context),
            "people" => People(data, account, started, context),
            _ => throw Invalid("kind")
        };
        return o =>
        {
            viewer.Write(o, account, started, context);
            capture(o);
        };
    }

    private static readonly (string Field, string Column)[] ProfileCounts = [
        ("posts","posts"), ("likes","likes"), ("media","media"), ("listed","listed"),
        ("followers","followers"), ("following","following")];
    private static readonly (string Field, string Column)[] PostCounts = [
        ("likes","like_count"), ("reposts","repost_count"), ("quotes","quote_count"),
        ("replies","reply_count"), ("bookmarks","bookmark_count"), ("views","impression_count")];

    private static Fields Counts(JsonElement data, (string Field, string Column)[] columns) =>
        columns.Where(c => data.Has(c.Field)).ToDictionary(c => c.Column, c => (object?)Number(data, c.Field));

    private static void PatchCounts(Observation o, string kind, string key, string id, Fields counts, long started, string? author = null)
    {
        if (counts.Count == 0 && author == null) return;
        var request = Request(o, started);
        var sample = new Sample(o, kind, key, request, new() { [id] = key });
        if (counts.Count == 0 && sample.Previous == null) return;
        if (author != null) sample.Set("account", author);
        foreach (var (name, value) in counts) sample.Set(name, value);
        sample.Save();
    }

    private sealed record User(string Id, Fields Profile, Fields Metrics, bool? ViewerFollows, bool? FollowsViewer)
    {
        internal static User Parse(JsonElement user)
        {
            var handle = user.Text("handle");
            if (user.Has("handle") && !IsHandle(handle)) throw Invalid("handle");
            var id = SiteData.Id(user, "id");
            if (user.Has("avatarUrl") && !Https(user.Text("avatarUrl"))) throw Invalid("avatarUrl");
            return new(id, new Fields { ["handle"] = handle, ["name"] = user.Text("name"),
                ["avatar_url"] = user.Text("avatarUrl"), ["bio"] = user.Text("bio") }, Counts(user, ProfileCounts),
                Flag(user, "viewerFollows"), Flag(user, "followsViewer"));
        }

        internal void Write(Observation o, string account, long started, Context? context)
        {
            var request = Request(o, started);
            var sample = new Sample(o, "user", Id, request, new());
            if (sample.Previous == null) sample.Set("user_id", Id);
            // Profiles do not carry. Preserve each supplied field's request order across segment rollover.
            foreach (var (field, value) in Id == account ? Profile : Profile.Concat(Metrics))
                if (value != null && request.AcceptCursor(o, $"request:user:{Id}:{field}", advance: true))
                    sample.Set(field, value);
            sample.Save();
            if (Id == account) PatchCounts(o, "account_metrics", Id, "account", Metrics, started);
            else
            {
                if (ViewerFollows is bool outgoing) Follow(o, context, account, account, Id, outgoing, started);
                if (FollowsViewer is bool incoming) Follow(o, context, account, Id, account, incoming, started);
            }
        }
    }

    private static void Follow(Observation o, Context? context, string account, string from, string to, bool present, long started,
        bool recordedEvent = false)
    {
        if (from == to) return;
        var key = $"{from}/{to}";
        var request = Request(o, started);
        if (o.Round.GetState("follow", key) == null)
        {
            if (context?.RecentNegativeFollows.TryGetValue(key, out var negative) == true && request.Order.CompareTo(negative.Order) < 0)
            {
                // A late list or action makes this previously skipped stranger queryable.
                if (!recordedEvent) return;
                request = negative;
                present = false;
            }
            if (!recordedEvent && !present)
            {
                if (context != null) context.RecentNegativeFollows[key] = request;
                return;
            }
        }
        context?.RecentNegativeFollows.Remove(key);
        var sample = new Sample(o, "follow", key, request, new() { ["account"] = account, ["follower_id"] = from, ["followed_id"] = to });
        sample.Set("present", present ? 1L : 0L);
        sample.Save();
    }

    private static Action<Observation> People(JsonElement data, string account, long started, Context? context)
    {
        var list = data.Text("list");
        if (list is not ("likers" or "retweeters" or "following" or "followers" or "verified_followers"))
            throw Invalid("list");
        var post = list is "likers" or "retweeters" ? Id(data, "postId") : null;
        var users = Array(data, "users").Select(User.Parse).DistinctBy(u => u.Id).ToArray();
        var first = Flag(data, "firstPage") ?? throw Invalid("firstPage");
        var last = Flag(data, "end");
        var sync = data.Has("syncId") ? Uuid(data, "syncId") : null;
        return o =>
        {
            // A user can open the reposts of someone else's post. The list itself does not identify its author.
            if (post != null && !OwnPost(o, account, post, context)) return;
            o.Round.WriteEvent("people_read", o.Time, new Fields { ["account"] = account, ["list"] = list,
                [FieldObservation.RequestedAtColumn] = started,
                ["post_id"] = post, ["first_page"] = first ? 1L : 0L, ["last_page"] = last == true ? 1L : null,
                ["user_ids"] = "[" + string.Join(",", users.Select(u => $"\"{u.Id}\"")) + "]", ["sync_id"] = sync }, "web");
            foreach (var user in users)
            {
                user.Write(o, account, started, context);
                if (post == null)
                {
                    var (from, to) = list == "following" ? (account, user.Id) : (user.Id, account);
                    Follow(o, context, account, from, to, true, started, recordedEvent: true);
                    continue;
                }
                var kind = list == "likers" ? "like" : "repost";
                o.Patch("post_reaction", $"{account}/{post}/{kind}/{user.Id}", new(new Fields {
                    ["account"] = account, ["post_id"] = post, ["kind"] = kind, ["user_id"] = user.Id }));
            }
        };
    }

    private static string? ContentJson(JsonElement data, string field)
    {
        if (!data.Has(field)) return null;
        var json = Json(data, field);
        if (field == "card") Preview(data.Field(field), true);
        else foreach (var item in Array(data, field))
        {
            if (field == "media") Preview(item, false);
            else if (field == "mentions")
            {
                Id(item, "id");
                foreach (var p in item.EnumerateObject())
                    if (p.Name == "hidden") _ = Flag(item, "hidden");
                    else if (p.Name != "id" && (p.Name != "handle" || !IsHandle(item.Text("handle")))) throw Invalid(field);
            }
            else if (item.ValueKind != JsonValueKind.String ||
                !(field == "urls" ? Uri.TryCreate(item.GetString(), UriKind.Absolute, out var url)
                    && url.Scheme is "http" or "https" && url.Host.Length > 0 : IsId(item.GetString()))) throw Invalid(field);
        }
        return json;

        void Preview(JsonElement item, bool card)
        {
            if (item.ValueKind != JsonValueKind.Object || !card && !item.Has("url")) throw Invalid(field);
            foreach (var p in item.EnumerateObject())
            {
                if (!card && p.Name == "durationMs") { Number(item, p.Name); continue; }
                if (!card && p.Name == "variants")
                {
                    foreach (var video in Array(item, "variants"))
                    {
                        if (!Https(video.Text("url"))) throw Invalid("variants");
                        foreach (var v in video.EnumerateObject())
                            if (v.Name == "bitrate") Number(video, v.Name);
                            else if (v.Name is not ("url" or "contentType") || v.Value.ValueKind != JsonValueKind.String)
                                throw Invalid("variants");
                    }
                    continue;
                }
                if (p.Value.ValueKind != JsonValueKind.String || !(p.Name switch
                {
                    "url" => Https(p.Value.GetString()),
                    "title" or "description" => card,
                    "type" or "alt" or "key" => !card,
                    _ => false
                })) throw Invalid(field);
            }
        }
    }

    private sealed record Tweet(string Id, User? Author, Fields Content, Fields Metrics)
    {
        internal static Tweet Parse(string id, JsonElement data)
        {
            var author = data.Has("author") ? User.Parse(data.Field("author")) : null;
            var text = data.Text("text") ?? throw Invalid("text");
            if (Encoding.UTF8.GetByteCount(text) > 100 * 1024) throw Invalid("text");
            if (data.Text("articleText") is string article && Encoding.UTF8.GetByteCount(article) > 100 * 1024)
                throw Invalid("articleText");
            var complete = data.Flag("textComplete") ?? throw Invalid("textComplete");
            return new(id, author, new Fields {
                ["post_id"] = id, ["created_at"] = data.Has("createdAt") ? Number(data, "createdAt") : null,
                ["author_id"] = author?.Id, ["text"] = text, ["text_complete"] = complete ? 1L : 0L,
                ["lang"] = data.Text("lang"), ["conversation_id"] = OptionalId(data, "conversationId"),
                ["in_reply_to_id"] = OptionalId(data, "inReplyToId"), ["quoted_id"] = OptionalId(data, "quotedId"),
                ["in_reply_to_user_id"] = OptionalId(data, "inReplyToUserId"), ["mentions_json"] = ContentJson(data, "mentions"),
                ["article_text"] = data.Text("articleText"),
                ["retweet_of_id"] = OptionalId(data, "retweetOfId"), ["urls_json"] = ContentJson(data, "urls"),
                ["media_json"] = ContentJson(data, "media"), ["card_json"] = ContentJson(data, "card"),
                ["article_title"] = data.Text("articleTitle"), ["client"] = data.Text("client"), ["edit_ids"] = ContentJson(data, "editIds")
            }, Counts(data.Field("metrics"), PostCounts));
        }

        internal void Write(Observation o, string account, long started, Context? context)
        {
            Author?.Write(o, account, started, context);
            if (Author?.Id == account && Content["retweet_of_id"] == null)
            {
                // A post without counters still needs to be recognized when its audience is opened later.
                if (Metrics.Count == 0 && o.Round.GetProgress("x-author:" + Id) == null) o.Round.SetProgress("x-author:" + Id, account);
                PatchCounts(o, "post_metrics", Id, "post_id", Metrics, started, Author.Id);
            }
            // tweet has no carry. Keep a one-bit deduplication marker across segments.
            var marker = "complete_text:" + Id;
            if (Content["text_complete"] is 1L)
            {
                if (o.Round.GetState("tweet", Id)?.Values.GetValueOrDefault("text_complete") is not 1L)
                    o.Round.SetProgress(marker, "1");
            }
            else if (o.Round.GetProgress(marker) != null)
            {
                Content.Remove("text");
                Content.Remove("text_complete");
            }
            o.Patch("tweet", Id, new(Content));
        }
    }

    private static Action<Observation> Page(JsonElement data, string account, long started, Context? context,
        string? list = null, string[]? members = null)
    {
        var membership = list is "likes" or "bookmarks" ? members!.ToHashSet() : null;
        var quoteId = OptionalId(data, "quoteId");
        // A standalone detail response may have no current engagement. Recheck
        // eligibility against this stream even after an outbox replay or reconnect.
        (string Id, string Body)? article = null;
        var posts = Array(data, "posts").Select(post =>
        {
            var id = Id(post, "id");
            var tweet = post.Has("content") ? Tweet.Parse(id, post.Field("content")) : null;
            if (post.Text("articleText") is string body)
            {
                if (article != null || tweet != null || string.IsNullOrWhiteSpace(body) ||
                    Encoding.UTF8.GetByteCount(body) > 100 * 1024) throw Invalid("articleText");
                article = (id, body);
            }
            return (id, tweet, liked: Flag(post, "liked"), bookmarked: Flag(post, "bookmarked"),
                reposted: Flag(post, "reposted"), inFolder: Flag(post, "inFolder") == true, inbox: Inbox(post));
        }).ToArray();
        if (article is { } candidate && context?.MissingArticles(account).Contains(candidate.Id) != true)
            article = null;
        var users = data.Has("users") ? Array(data, "users").Select(User.Parse).ToArray() : [];
        return o =>
        {
            foreach (var user in users) user.Write(o, account, started, context);
            var related = new HashSet<string>();
            var quoted = quoteId == null ? null : posts.FirstOrDefault(p => p.id == quoteId).tweet;
            var quotingOwnPost = quoteId != null && (quoted?.Author is { } author
                ? author.Id == account && quoted.Content["retweet_of_id"] == null
                : OwnPost(o, account, quoteId, context));
            foreach (var p in posts)
            {
                // A positive list entry supersedes a stale flag in the same response.
                var listed = membership?.Contains(p.id) == true;
                var known = Engagement(o, context, account, p.id, started,
                    listed && list == "likes" ? true : p.liked, listed && list == "bookmarks" ? true : p.bookmarked,
                    p.reposted, recordedEvent: listed);
                var inbox = p.inbox;
                if (quotingOwnPost && inbox != "reply" && p.tweet?.Author != null &&
                    p.tweet.Content["quoted_id"] as string == quoteId) inbox = "quote";
                if (inbox != null && p.tweet?.Author is { } sender && sender.Id != account && p.tweet.Content["retweet_of_id"] == null)
                    o.Patch("inbox_message", $"{account}/{p.id}", new(new Fields {
                        ["account"] = account, ["kind"] = inbox, ["post_id"] = p.id }));
                if (known || p.inFolder || inbox != null || p.tweet?.Author?.Id == account) related.Add(p.id);
            }
            if (membership != null)
                foreach (var id in membership.Except(posts.Select(p => p.id)))
                    Engagement(o, context, account, id, started, list == "likes" ? true : null,
                        list == "bookmarks" ? true : null, null, recordedEvent: true);
            WriteTweets(o, account, started, posts.Select(p => p.tweet).OfType<Tweet>(), related, context);
            if (article is { } item)
                o.Patch("tweet", item.Id, new(new Fields { ["post_id"] = item.Id, ["article_text"] = item.Body }));
        };
    }

    private static string? Inbox(JsonElement post) => !post.Has("inbox") ? null :
        post.Text("inbox") is ("reply" or "quote" or "mention") and var kind ? kind : throw Invalid("inbox");

    private static readonly string[] References = ["quoted_id", "in_reply_to_id", "retweet_of_id"];

    private static void WriteTweets(Observation o, string account, long started, IEnumerable<Tweet> tweets, HashSet<string> roots, Context? context)
    {
        var selected = new HashSet<string>(roots);
        foreach (var t in tweets)
        {
            if (!roots.Contains(t.Id)) continue;
            foreach (var field in References)
                if (t.Content[field] is string id) selected.Add(id);
        }
        foreach (var t in tweets)
            if (selected.Contains(t.Id) && (t.Content["retweet_of_id"] == null || t.Author?.Id == account)) t.Write(o, account, started, context);
    }

    private static bool Engagement(Observation o, Context? context, string account, string id, long started,
        bool? liked, bool? bookmarked, bool? reposted, bool recordedEvent = false)
    {
        var key = $"{account}/{id}";
        var request = Request(o, started);
        Sample NewSample(FieldObservation source) => new(o, "engagement", key, source, new() { ["account"] = account, ["post_id"] = id });
        var recent = context?.RecentNegativeEngagements;
        // Ignore stale flags before deciding whether the post is related to this account.
        liked = Filter("liked", liked);
        bookmarked = Filter("bookmarked", bookmarked);
        reposted = Filter("reposted", reposted);
        if (!recordedEvent && liked != true && bookmarked != true && reposted != true &&
            o.Round.GetState("engagement", key) == null)
        {
            if (recent != null)
            {
                if (liked == false) recent[(key, "liked")] = request;
                if (bookmarked == false) recent[(key, "bookmarked")] = request;
                if (reposted == false) recent[(key, "reposted")] = request;
            }
            return false;
        }
        var sample = NewSample(request);
        if (liked.HasValue) sample.Set("liked", liked.Value ? 1L : 0L);
        if (bookmarked.HasValue) sample.Set("bookmarked", bookmarked.Value ? 1L : 0L);
        if (reposted.HasValue) sample.Set("reposted", reposted.Value ? 1L : 0L);
        sample.Save();
        return true;

        bool? Filter(string field, bool? value)
        {
            if (!value.HasValue || recent == null || !recent.TryGetValue((key, field), out var negative)) return value;
            if (request.Order.CompareTo(negative.Order) >= 0)
            {
                recent.Remove((key, field));
                return value;
            }
            if (recordedEvent)
            {
                var restored = NewSample(negative);
                restored.Set(field, 0L);
                restored.Save();
                recent.Remove((key, field));
            }
            return null;
        }
    }

    private static void Folder(Observation o, string account, string id, string? name, long started)
    {
        var key = $"{account}/{id}";
        var request = Request(o, started);
        var sample = new Sample(o, "folder", key, request, new() { ["account"] = account, ["folder_id"] = id });
        if (name == null)
        {
            if (sample.Compare("name") >= 0 && request.AcceptCursor(o, "deleted-folder:" + key, advance: true))
                o.Round.WriteState("folder", key, "gone", o.Time, o.Kind);
            return;
        }
        if (sample.Previous == null && !request.AcceptCursor(o, "deleted-folder:" + key)) return;
        sample.Set("name", name);
        sample.Save();
    }

    private static void Item(Observation o, string account, string folder, string post, bool present, long started)
    {
        var key = $"{account}/{folder}/{post}";
        var sample = new Sample(o, "folder_item", key, Request(o, started),
            new() { ["account"] = account, ["folder_id"] = folder, ["post_id"] = post });
        sample.Set("present", present ? 1L : 0L);
        sample.Save();
    }

    private static Action<Observation> Folders(JsonElement data, string account, long started)
    {
        var folders = Array(data, "folders").Select(f => (id: Id(f, "id"), name: f.Text("name") ?? throw Invalid("name"))).ToArray();
        return o =>
        {
            foreach (var (id, name) in folders) Folder(o, account, id, name, started);
        };
    }

    private static Action<Observation> ActionEvent(JsonElement data, string account, long started, Context? context)
    {
        var action = data.Text("action");
        var post = action switch
        {
            "like" or "unlike" or "bookmark" or "unbookmark" or "repost" or "unrepost" or
            "post" or "reply" or "quote" or "delete" or "folder_add" or "folder_remove" => Id(data, "postId"),
            "follow" or "unfollow" or "folder_create" or "folder_delete" or "folder_rename" => null,
            _ => throw Invalid("action")
        };
        var folder = action.StartsWith("folder_", StringComparison.Ordinal) ? Id(data, "folderId") : null;
        var name = action is "folder_create" or "folder_rename" ? data.Text("name") ?? throw Invalid("name") : null;
        var user = action is "follow" or "unfollow" ? User.Parse(data.Field("user")) : null;
        var tweets = data.Has("posts") ? Array(data, "posts").Select(p => Tweet.Parse(Id(p, "id"), p.Field("content"))).ToArray() : [];
        // The original addresses the engagement. Only the returned repost identifies this publication.
        var repost = action == "repost" ? tweets.FirstOrDefault(t => t.Author?.Id == account &&
            t.Content["retweet_of_id"] as string == post)?.Id : null;
        return o =>
        {
            o.Round.WriteEvent("action", o.Time, new Fields { ["account"] = account, ["action"] = action,
                [FieldObservation.RequestedAtColumn] = started,
                ["post_id"] = post, ["repost_id"] = repost, ["user_id"] = user?.Id, ["folder_id"] = folder }, via: "web");
            user?.Write(o, account, started, context);
            switch (action)
            {
                case "follow": case "unfollow":
                    Follow(o, context, account, account, user!.Id, action == "follow", started, recordedEvent: true);
                    break;
                case "like": case "unlike": case "bookmark": case "unbookmark": case "repost": case "unrepost":
                    Engagement(o, context, account, post!, started, action is "like" or "unlike" ? action == "like" : null,
                        action is "bookmark" or "unbookmark" ? action == "bookmark" : null,
                        action is "repost" or "unrepost" ? action == "repost" : null, recordedEvent: true);
                    break;
                case "folder_create": case "folder_rename": Folder(o, account, folder!, name!, started); break;
                case "folder_delete": Folder(o, account, folder!, null, started); break;
                case "folder_add": case "folder_remove": Item(o, account, folder!, post!, action == "folder_add", started); break;
            }
            if (post != null)
            {
                var roots = new HashSet<string> { post };
                foreach (var t in tweets)
                    if (t.Author?.Id == account && t.Content["retweet_of_id"] as string == post) roots.Add(t.Id);
                WriteTweets(o, account, started, tweets, roots, context);
            }
        };
    }

    private static Action<Observation> ListRead(JsonElement data, string account, long started, Context? context)
    {
        var list = data.Text("list");
        if (list is not ("likes" or "bookmarks" or "posts" or "reposts" or "folder")) throw Invalid("list");
        var folder = list == "folder" ? Id(data, "folderId") : null;
        var first = data.Flag("firstPage") ?? throw Invalid("firstPage");
        var last = Flag(data, "end");
        var ids = Array(data, "postIds").Select(p => p.ValueKind == JsonValueKind.String && IsId(p.GetString())
            ? p.GetString()! : throw Invalid("postIds")).ToArray();
        var json = Json(data, "postIds");
        var page = Page(data, account, started, context, list, ids);
        var sync = data.Has("syncId") ? Uuid(data, "syncId") : null;
        return o =>
        {
            page(o);
            o.Round.WriteEvent("list_read", o.Time, new Fields { ["account"] = account, ["list"] = list,
                [FieldObservation.RequestedAtColumn] = started,
                ["folder_id"] = folder, ["first_page"] = first ? 1L : 0L, ["last_page"] = last == true ? 1L : null,
                ["post_ids"] = json, ["sync_id"] = sync }, via: "web");
            if (folder != null) foreach (var id in ids) Item(o, account, folder, id, true, started);
        };
    }

    private static Action<Observation> Diagnostic(JsonElement data)
    {
        var evidence = data.Text("evidence");
        var operation = data.Text("operation");
        if (!DriftProbe.IsName(operation)) throw Invalid("operation");
        var field = data.Text("field");
        if (field != null && !DriftProbe.IsName(field)) throw Invalid("field");
        if (evidence == "schema_broken")
        {
            var reason = data.Text("reason");
            if (reason == "invalid_variant" && field is "operation" or "__typename")
                return o => new DriftProbe(o.Round, operation!, observedAt: o.Time).Broken(field);
            if (reason is not ("hook" or "invalid_json" or "schema_mismatch" or "action_unrecognized"))
                throw Invalid("reason");
            var path = field == null ? reason : $"{reason}.{field}";
            var shape = data.Has("shape") ? SiteSignals.Shape(data) : default;
            return o => new DriftProbe(o.Round, operation!, observedAt: o.Time).Broken(path, shape,
                value: reason == "hook" ? null : operation);
        }
        if (evidence is not ("hook_silent" or "account_unresolved" or "account_mismatch" or "sync_failed"
            or "http_error" or "delivery_rejected" or "action_failed")) throw Invalid("evidence");
        var extra = data.Has("bytes") ? $" bytes={Number(data, "bytes")}" : "";
        if (evidence == "action_failed")
        {
            var codes = Array(data, "codes").Select(code =>
                code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var n) ? n : throw Invalid("codes"));
            Json(data, "codes");
            extra = " codes=" + string.Join(",", codes);
        }
        return o => SiteSignals.Coverage(o.Round, "x", o.Profile, o.Session, o.Time, evidence, operation!, field, extra);
    }
}
