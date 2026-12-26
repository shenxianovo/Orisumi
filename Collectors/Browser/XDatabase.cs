using System.Text;
using System.Text.Json;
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
        internal Lazy<Dictionary<string, string>> PriorAuthors { get; } = new(() => XDatabase.PriorAuthors(store, stream));
        private sealed record Cached<T>((string Path, long Length, long Ticks)[] Files, T Value);
        private Dictionary<string, Cached<Dictionary<string, (long Started, bool Present)>>> follows = new();
        private Dictionary<string, Cached<XEngagementHistory>> engagements = new();
        private bool checkedFollows, checkedEngagements;

        internal void BeginDelivery() => checkedFollows = checkedEngagements = false;

        // Check each kind only on the first observation requiring history in a delivery.
        private Dictionary<string, Cached<T>> Refresh<T>(Dictionary<string, Cached<T>> cache, Func<string, IEnumerable<string>, T> read)
        {
            var current = new Dictionary<string, Cached<T>>();
            foreach (var id in store.FactStreams("x"))
            {
                var files = PriorPaths(store, stream, id).Select(path =>
                {
                    var file = new FileInfo(path);
                    return (Path: path, file.Length, file.LastWriteTimeUtc.Ticks);
                }).ToArray();
                if (!cache.TryGetValue(id, out var entry) || !entry.Files.SequenceEqual(files))
                    entry = new(files, read(id, files.Select(f => f.Path)));
                current[id] = entry;
            }
            return current;
        }

        internal (long Started, bool Present)? PriorFollow(string key)
        {
            if (!checkedFollows)
            {
                follows = Refresh(follows, ReadFollows);
                checkedFollows = true;
            }
            (long Started, bool Present)? latest = null;
            foreach (var entry in follows.Values)
                if (entry.Value.TryGetValue(key, out var row) && (latest == null || row.Started > latest.Value.Started))
                    latest = row;
            return latest;
        }

        private static Dictionary<string, (long Started, bool Present)> ReadFollows(string id, IEnumerable<string> paths)
        {
            var states = new Dictionary<string, (long Started, bool Present)>(StringComparer.Ordinal);
            foreach (var row in XFollowObservation.Read(id, paths).OrderBy(r => r.Started))
                states[row.Key] = (row.Started, row.Present);
            return states;
        }

        internal (long Started, bool Present)? PriorEngagement(SegmentRound round, string key, string flag)
        {
            if (!checkedEngagements)
            {
                engagements = Refresh(engagements, (_, paths) => new XEngagementHistory(paths));
                engagements[stream].Value.Refresh(round);
                checkedEngagements = true;
            }
            // Compare the newest known state across all streams, including local committed rows.
            (long Started, bool Present)? latest = null;
            foreach (var entry in engagements.Values)
                if (entry.Value.Latest(key, flag) is { } row && (latest == null || row.Started > latest.Value.Started))
                    latest = row;
            return latest;
        }

        // Tracks latest request timestamps for skipped unknown negative observations within this connection
        // without bloating SQLite _progress for every stranger seen on the timeline.
        internal Dictionary<string, Request> RecentNegativeFollows { get; } = new(StringComparer.Ordinal);
        internal Dictionary<(string Key, string Flag), Request> RecentNegativeEngagements { get; } = new();
    }

    // The active segment is read from the current round. Older imports did not carry follows at rollover.
    private static IEnumerable<string> PriorPaths(Store store, string stream, string id)
    {
        var paths = store.LatestSegments("facts", "x", id).Select(s => s.Path);
        return id == stream ? paths.SkipLast(1) : paths;
    }

    // Opening a list by URL does not necessarily load the post first. Older imports
    // have no per-post progress marker. Read their authors only on the first miss.
    internal static Dictionary<string, string> PriorAuthors(Store store, string stream)
    {
        var authors = new Dictionary<string, string>();
        foreach (var id in store.FactStreams("x"))
        {
            foreach (var (post, row) in SegmentFolder.FoldLatest(PriorPaths(store, stream, id).ToArray(), "tweet"))
                if (row.Values.GetValueOrDefault("author_id") is string author && row.Values.GetValueOrDefault("retweet_of_id") == null)
                    authors[post] = author;
        }
        return authors;
    }

    private static bool OwnPost(Observation o, string account, string post, Context? context)
    {
        if (o.Round.GetProgress("x-author:" + post) is string owner) return owner == account;
        var current = o.Round.GetState("tweet", post)?.Values;
        if (current?.GetValueOrDefault("retweet_of_id") != null) return false;
        var author = current?.GetValueOrDefault("author_id") as string ?? context?.PriorAuthors.Value.GetValueOrDefault(post);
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
        if (kind == "schema" && data.Has("schema")) return _ => { };
        if (kind == "diagnostic")
            return data.Field("evidence") is { ValueKind: JsonValueKind.String } evidence && evidence.ValueEquals("schema_broken")
                ? SiteSignals.Signal(data, Diagnostic, "graphql") : Diagnostic(data);
        if (kind == "sync") return Sync(data, "x");
        var account = Id(data, "account");
        var viewer = data.Has("viewer") ? User.Parse(data.Field("viewer")) : null;
        if (viewer != null && viewer.Id != account) throw Invalid("viewer");
        var started = data.Has("startedAt") ? Number(data, "startedAt") : long.MaxValue;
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
            context?.BeginDelivery();
            viewer?.Write(o, account, started, context);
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

    private static void PatchCounts(Observation o, string kind, string key, string id, Fields counts, long started)
    {
        var values = counts.Where(p => Accept(o, kind, key, p.Key, started)).ToDictionary();
        if (values.Count == 0) return;
        values[id] = key;
        o.Patch(kind, key, new(values));
    }

    private sealed record User(string Id, Fields Profile, Fields Metrics, bool? ViewerFollows, bool? FollowsViewer)
    {
        internal static User Parse(JsonElement user)
        {
            var handle = user.Text("handle");
            if (user.Has("handle") && !IsHandle(handle)) throw Invalid("handle");
            var id = SiteData.Id(user, "id");
            if (user.Has("avatarUrl") && !Https(user.Text("avatarUrl"))) throw Invalid("avatarUrl");
            return new(id, new Fields { ["user_id"] = id, ["handle"] = handle, ["name"] = user.Text("name"),
                ["avatar_url"] = user.Text("avatarUrl"), ["bio"] = user.Text("bio") }, Counts(user, ProfileCounts),
                Flag(user, "viewerFollows"), Flag(user, "followsViewer"));
        }

        internal void Write(Observation o, string account, long started, Context? context)
        {
            o.Patch("user", Id, new(Profile));
            if (Id == account) PatchCounts(o, "account_metrics", Id, "account", Metrics, started);
            else
            {
                PatchCounts(o, "user", Id, "user_id", Metrics, started);
                if (ViewerFollows is bool outgoing) Follow(o, context, account, Id, outgoing, started);
                if (FollowsViewer is bool incoming) Follow(o, context, Id, account, incoming, started);
            }
        }
    }

    private static void WriteState(Observation o, string kind, string key, SegmentState? old, Fields values,
        Request request, bool confirm = false)
    {
        if (request.Explicit) values["started_at"] = request.At;
        string[]? unknown = !request.Explicit && old?.Values.GetValueOrDefault("started_at") != null ? ["started_at"] : null;
        // A later conflict exposes an earlier observation. Keep both its flag and original time.
        if (confirm) o.Round.WriteState(kind, key, "set", request.Observed, o.Kind, values, unknown);
        else o.Patch(kind, key, new(values, unknown));
        foreach (var field in values.Keys)
            if (field is "present" or "liked" or "bookmarked" or "reposted")
                MarkPersisted(o, kind, key, field, request);
    }

    // Events survive even when Accept rejects their state patches. Only the conflicting
    // field needs confirmation, regardless of which field last changed started_at.
    private static void ConfirmState(Observation o, string kind, string key, string field, long started, bool eventPresent)
    {
        var opposite = eventPresent ? 0L : 1L;
        var old = o.Round.GetState(kind, key);
        if (!Equals(old?.Values.GetValueOrDefault(field), opposite)) return;
        if (LastRequest(o, kind, key, field) is { Persisted: false } last && last.At > Request.From(o, started).At)
            WriteState(o, kind, key, old, new Fields { [field] = opposite }, last, confirm: true);
    }

    private static void Follow(Observation o, Context? context, string from, string to, bool present, long started,
        bool recordedEvent = false)
    {
        if (from == to) return;
        var key = $"{from}/{to}";
        var request = Request.From(o, started);
        var old = o.Round.GetState("follow", key);
        var restoreNegative = false;
        if (old == null && context?.RecentNegativeFollows.TryGetValue(key, out var negative) == true && request.At < negative.At)
        {
            // The late list or action now makes this previously skipped stranger queryable.
            if (!recordedEvent) return;
            restoreNegative = true;
            request = negative;
            present = false;
        }
        if (!recordedEvent && old == null && !present && context?.PriorFollow(key) is not { Present: true })
        {
            if (context != null && (!context.RecentNegativeFollows.TryGetValue(key, out var prev) || request.At > prev.At))
                context.RecentNegativeFollows[key] = request;
            return;
        }
        if (!Accept(o, "follow", key, "present", request))
        {
            if (recordedEvent) ConfirmState(o, "follow", key, "present", started, present);
            return;
        }
        context?.RecentNegativeFollows.Remove(key);
        var next = present ? 1L : 0L;
        if (old != null && Equals(old.Values.GetValueOrDefault("present"), next))
        {
            var prior = old.Values.GetValueOrDefault("started_at") as long? ?? old.Values.GetValueOrDefault("read_at") as long? ?? old.At;
            if (context?.PriorFollow(key) is { } peer && peer.Present != present && request.At >= peer.Started && peer.Started > prior)
                WriteState(o, "follow", key, old, new Fields { ["present"] = next }, request, confirm: true);
            return;
        }
        var values = new Fields { ["follower_id"] = from, ["followed_id"] = to, ["present"] = next };
        WriteState(o, "follow", key, old, values, request, confirm: restoreNegative);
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
                ["started_at"] = started == long.MaxValue ? null : started,
                ["post_id"] = post, ["first_page"] = first ? 1L : 0L, ["last_page"] = last == true ? 1L : null,
                ["user_ids"] = "[" + string.Join(",", users.Select(u => $"\"{u.Id}\"")) + "]", ["sync_id"] = sync }, "web");
            foreach (var user in users)
            {
                user.Write(o, account, started, context);
                if (post == null)
                {
                    var (from, to) = list == "following" ? (account, user.Id) : (user.Id, account);
                    Follow(o, context, from, to, true, started, recordedEvent: true);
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
                if (o.Round.GetProgress("x-author:" + Id) == null) o.Round.SetProgress("x-author:" + Id, account);
                PatchCounts(o, "post_metrics", Id, "post_id", Metrics, started);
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

    private static Action<Observation> Page(JsonElement data, string account, long started, Context? context)
    {
        var quoteId = OptionalId(data, "quoteId");
        var posts = Array(data, "posts").Select(post =>
        {
            var id = Id(post, "id");
            var tweet = post.Has("content") ? Tweet.Parse(id, post.Field("content")) : null;
            return (id, tweet, liked: Flag(post, "liked"), bookmarked: Flag(post, "bookmarked"),
                reposted: Flag(post, "reposted"), inFolder: Flag(post, "inFolder") == true, inbox: Inbox(post));
        }).ToArray();
        var users = data.Has("users") ? Array(data, "users").Select(User.Parse).ToArray() : [];
        return o =>
        {
            foreach (var user in users) user.Write(o, account, started, context);
            var related = new HashSet<string>();
            var quotingOwnPost = quoteId != null && OwnPost(o, account, quoteId, context);
            foreach (var p in posts)
            {
                var known = Engagement(o, context, account, p.id, started, p.liked, p.bookmarked, p.reposted);
                var inbox = p.inbox;
                if (quotingOwnPost && inbox != "reply" && p.tweet?.Author != null &&
                    p.tweet.Content["quoted_id"] as string == quoteId) inbox = "quote";
                if (inbox != null && p.tweet?.Author?.Id != account && p.tweet?.Content["retweet_of_id"] == null)
                    o.Patch("inbox_message", $"{account}/{p.id}", new(new Fields {
                        ["account"] = account, ["kind"] = inbox, ["post_id"] = p.id }));
                if (known || p.inFolder || inbox != null || p.tweet?.Author?.Id == account) related.Add(p.id);
            }
            WriteTweets(o, account, started, posts.Select(p => p.tweet).OfType<Tweet>(), related, context);
        };
    }

    private static string? Inbox(JsonElement post) => !post.Has("inbox") ? null :
        post.Text("inbox") is ("reply" or "quote" or "mention") and var kind ? kind : throw Invalid("inbox");

    private static void WriteTweets(Observation o, string account, long started, IEnumerable<Tweet> tweets, HashSet<string> roots, Context? context)
    {
        var selected = new HashSet<string>(roots);
        foreach (var t in tweets)
        {
            if (!roots.Contains(t.Id)) continue;
            foreach (var field in new[] { "quoted_id", "in_reply_to_id", "retweet_of_id" })
                if (t.Content[field] is string id) selected.Add(id);
        }
        foreach (var t in tweets)
            if (selected.Contains(t.Id) && (t.Content["retweet_of_id"] == null || t.Author?.Id == account)) t.Write(o, account, started, context);
    }

    private static bool Engagement(Observation o, Context? context, string account, string id, long started,
        bool? liked, bool? bookmarked, bool? reposted, bool action = false)
    {
        var key = $"{account}/{id}";
        var old = o.Round.GetState("engagement", key);
        var request = Request.From(o, started);
        if (!action && old == null && liked != true && bookmarked != true && reposted != true)
        {
            var known = liked == false && context?.PriorEngagement(o.Round, key, "liked") is { Present: true } ||
                bookmarked == false && context?.PriorEngagement(o.Round, key, "bookmarked") is { Present: true };
            if (!known)
            {
                if (context != null)
                {
                    if (liked == false) Remember(key, "liked");
                    if (bookmarked == false) Remember(key, "bookmarked");
                }
                return false;
            }
        }
        var values = new Fields();
        Set("liked", liked);
        Set("bookmarked", bookmarked);
        Set("reposted", reposted);
        if (values.Count == 0) return old != null;
        values["account"] = account;
        values["post_id"] = id;
        WriteState(o, "engagement", key, old, values, request);
        return true;

        void Remember(string itemKey, string flag)
        {
            if (!context!.RecentNegativeEngagements.TryGetValue((itemKey, flag), out var prev) || request.At > prev.At)
                context.RecentNegativeEngagements[(itemKey, flag)] = request;
        }

        void Set(string field, bool? value)
        {
            if (!value.HasValue) return;
            if (!action && old == null && value.Value && field is "liked" or "bookmarked" &&
                context?.RecentNegativeEngagements.TryGetValue((key, field), out var neg) == true && request.At < neg.At)
                return;
            if (!Accept(o, "engagement", key, field, request, out var last))
            {
                if (action && field is "liked" or "bookmarked")
                    ConfirmState(o, "engagement", key, field, started, value.Value);
                return;
            }
            if (field is "liked" or "bookmarked") context?.RecentNegativeEngagements.Remove((key, field));
            var next = value.Value ? 1L : 0L;
            if (!Equals(old?.Values.GetValueOrDefault(field), next)) values[field] = next;
            // The committed history cannot see an earlier occurrence of this post in the same page.
            else if (field is "liked" or "bookmarked" &&
                context?.PriorEngagement(o.Round, key, field) is { } peer && peer.Present != value.Value &&
                request.At >= peer.Started && (last is not { Persisted: true } || last.Value.At < peer.Started))
                WriteState(o, "engagement", key, old, new Fields { [field] = next }, request, confirm: true);
        }
    }

    private static void Folder(Observation o, string account, string id, string name, long started)
    {
        var key = $"{account}/{id}";
        if (!Accept(o, "folder", key, "name", started)) return;
        o.Patch("folder", key, new(new Fields { ["account"] = account, ["folder_id"] = id, ["name"] = name }));
    }

    private static void Item(Observation o, string account, string folder, string post, bool present, long started)
    {
        var key = $"{account}/{folder}/{post}";
        if (!Accept(o, "folder_item", key, "present", started)) return;
        o.Patch("folder_item", key, new(new Fields {
            ["account"] = account, ["folder_id"] = folder, ["post_id"] = post, ["present"] = present ? 1L : 0L }));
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
        return o =>
        {
            o.Round.WriteEvent("action", o.Time, new Fields { ["account"] = account, ["action"] = action,
                ["started_at"] = started == long.MaxValue ? null : started,
                ["post_id"] = post, ["user_id"] = user?.Id, ["folder_id"] = folder }, via: "web");
            user?.Write(o, account, started, context);
            switch (action)
            {
                case "follow": case "unfollow":
                    Follow(o, context, account, user!.Id, action == "follow", started, recordedEvent: true);
                    break;
                case "like": case "unlike": case "bookmark": case "unbookmark": case "repost": case "unrepost":
                    Engagement(o, context, account, post!, started, action is "like" or "unlike" ? action == "like" : null,
                        action is "bookmark" or "unbookmark" ? action == "bookmark" : null,
                        action is "repost" or "unrepost" ? action == "repost" : null, action: true);
                    break;
                case "folder_create": case "folder_rename": Folder(o, account, folder!, name!, started); break;
                case "folder_delete":
                    if (Accept(o, "folder", $"{account}/{folder}", "name", started))
                        o.Round.WriteState("folder", $"{account}/{folder}", "gone", o.Time, o.Kind);
                    break;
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
        var sync = data.Has("syncId") ? Uuid(data, "syncId") : null;
        return o =>
        {
            o.Round.WriteEvent("list_read", o.Time, new Fields { ["account"] = account, ["list"] = list,
                ["started_at"] = started == long.MaxValue ? null : started,
                ["folder_id"] = folder, ["first_page"] = first ? 1L : 0L, ["last_page"] = last == true ? 1L : null,
                ["post_ids"] = json, ["sync_id"] = sync }, via: "web");
            if (list is "likes" or "bookmarks")
            {
                var flag = list == "likes" ? "liked" : "bookmarked";
                var eventAt = Request.From(o, started).At;
                foreach (var id in ids)
                {
                    var key = $"{account}/{id}";
                    if (o.Round.GetState("engagement", key) == null &&
                        context?.RecentNegativeEngagements.TryGetValue((key, flag), out var neg) == true && eventAt < neg.At)
                    {
                        Accept(o, "engagement", key, flag, neg);
                        context.RecentNegativeEngagements.Remove((key, flag));
                        WriteState(o, "engagement", key, null, new Fields { ["account"] = account, ["post_id"] = id, [flag] = 0L }, neg, confirm: true);
                    }
                    else ConfirmState(o, "engagement", key, flag, started, eventPresent: true);
                }
            }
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
