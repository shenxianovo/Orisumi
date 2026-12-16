using System.Text;
using System.Text.Json;
using Orisumi.Capture.Segments;
using Observation = Orisumi.Collectors.Browser.BrowserDatabase.Observation;
using Fields = System.Collections.Generic.Dictionary<string, object?>;

namespace Orisumi.Collectors.Browser;

internal static class XDatabase
{
    private static InvalidDataException Invalid(string field) => new(field);
    private static bool IsId(string? value) => value is { Length: > 0 and <= 20 } && value[0] != '0' && value.All(char.IsAsciiDigit);
    private static string Id(JsonElement data, string field)
        => data.Text(field) is string value && IsId(value) ? value : throw Invalid(field);
    private static string? OptionalId(JsonElement data, string field) => data.Has(field) ? Id(data, field) : null;
    private static string Uuid(JsonElement data, string field)
        => Guid.TryParseExact(data.Text(field), "D", out var value) ? value.ToString() : throw Invalid(field);
    private static long Number(JsonElement data, string field)
        => data.Field(field) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var value) && value >= 0
            ? value : throw Invalid(field);
    private static bool? Flag(JsonElement data, string field) => data.Has(field) ? data.Flag(field) ?? throw Invalid(field) : null;
    private static JsonElement.ArrayEnumerator Array(JsonElement data, string field)
        => data.Field(field) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : throw Invalid(field);
    private static bool IsHandle(string? value)
        => value is { Length: > 0 and <= 15 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    private static bool Https(string? value) => value != null && value.StartsWith("https://", StringComparison.Ordinal)
        && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0;

    internal static Action<Observation> Prepare(string kind, JsonElement data)
    {
        var capture = PrepareDelivery(kind, data);
        var schema = data.Has("schema") ? Signal(data.Field("schema"), Schema) : null;
        var issues = data.Has("issues") ? Signal(data.Field("issues"), items =>
        {
            var diagnostics = items.Elements().Select(Diagnostic).ToArray();
            return o => { foreach (var issue in diagnostics) issue(o); };
        }) : null;
        return o =>
        {
            schema?.Invoke(o);
            issues?.Invoke(o);
            capture(o);
        };
    }

    // Only decode optional diagnostics here. Write failures still roll the whole observation back.
    private static Action<Observation> Signal(JsonElement data, Func<JsonElement, Action<Observation>> parse)
    {
        try
        {
            if (Encoding.UTF8.GetByteCount(data.GetRawText()) > 64 * 1024) throw Invalid("schema");
            return parse(data);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or JsonException)
        {
            return o => new DriftProbe(o.Round, "graphql", observedAt: o.Time).Broken("schema_payload");
        }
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
            return (path, value!, Shape(item));
        }
        var variants = Array(schema, "variants").Select(Parse).ToArray();
        return o =>
        {
            var drift = new DriftProbe(o.Round, operation!, observedAt: o.Time);
            foreach (var (path, value, shape) in variants) drift.Variant(path, value, shape);
        };
    }

    private static JsonElement Shape(JsonElement data) =>
        data.Field("shape") is { ValueKind: JsonValueKind.Object } shape ? shape : throw Invalid("shape");

    private static Action<Observation> PrepareDelivery(string kind, JsonElement data)
    {
        if (kind == "schema" && data.Has("schema")) return _ => { };
        if (kind == "diagnostic")
            return data.Field("evidence") is { ValueKind: JsonValueKind.String } evidence && evidence.ValueEquals("schema_broken")
                ? Signal(data, Diagnostic) : Diagnostic(data);
        if (kind == "sync") return Sync(data);
        var account = Id(data, "account");
        var viewer = data.Has("viewer") ? User.Parse(data.Field("viewer")) : null;
        if (viewer != null && viewer.Id != account) throw Invalid("viewer");
        var started = data.Has("startedAt") ? Number(data, "startedAt") : long.MaxValue;
        Action<Observation> capture = kind switch
        {
            "page" => Page(data, account, started),
            "action" => ActionEvent(data, account),
            "folders" => Folders(data, account, started),
            "list_read" => ListRead(data, account, started),
            _ => throw Invalid("kind")
        };
        return o =>
        {
            viewer?.Write(o);
            capture(o);
        };
    }

    private sealed record User(string Id, string? Handle, string? Name)
    {
        internal static User Parse(JsonElement user)
        {
            var handle = user.Text("handle");
            if (user.Has("handle") && !IsHandle(handle)) throw Invalid("handle");
            return new(XDatabase.Id(user, "id"), handle, user.Text("name"));
        }

        internal void Write(Observation o) => o.Patch("user", Id, new(new Fields
            { ["user_id"] = Id, ["handle"] = Handle, ["name"] = Name }));
    }

    private static string Json(JsonElement data, string field)
    {
        var json = data.Field(field).GetRawText();
        if (Encoding.UTF8.GetByteCount(json) > 64 * 1024) throw Invalid(field);
        return json;
    }

    private static string? ContentJson(JsonElement data, string field)
    {
        if (!data.Has(field)) return null;
        var json = Json(data, field);
        if (field == "card") Preview(data.Field(field), true);
        else foreach (var item in Array(data, field))
        {
            if (field == "media") Preview(item, false);
            else if (item.ValueKind != JsonValueKind.String ||
                !(field == "urls" ? Https(item.GetString()) : IsId(item.GetString()))) throw Invalid(field);
        }
        return json;

        void Preview(JsonElement item, bool card)
        {
            if (item.ValueKind != JsonValueKind.Object || !card && !item.Has("url")) throw Invalid(field);
            foreach (var p in item.EnumerateObject())
                if (p.Value.ValueKind != JsonValueKind.String || !(p.Name switch
                {
                    "url" => Https(p.Value.GetString()),
                    "title" or "description" => card,
                    "type" or "alt" => !card,
                    _ => false
                })) throw Invalid(field);
        }
    }

    private sealed record Tweet(string Id, User? Author, Fields Content)
    {
        internal static Tweet Parse(string id, JsonElement data)
        {
            var author = data.Has("author") ? User.Parse(data.Field("author")) : null;
            var text = data.Text("text") ?? throw Invalid("text");
            if (Encoding.UTF8.GetByteCount(text) > 100 * 1024) throw Invalid("text");
            var complete = data.Flag("textComplete") ?? throw Invalid("textComplete");
            return new(id, author, new Fields {
                ["post_id"] = id, ["created_at"] = data.Has("createdAt") ? Number(data, "createdAt") : null,
                ["author_id"] = author?.Id, ["text"] = text, ["text_complete"] = complete ? 1L : 0L,
                ["lang"] = data.Text("lang"), ["conversation_id"] = OptionalId(data, "conversationId"),
                ["in_reply_to_id"] = OptionalId(data, "inReplyToId"), ["quoted_id"] = OptionalId(data, "quotedId"),
                ["retweet_of_id"] = OptionalId(data, "retweetOfId"), ["urls_json"] = ContentJson(data, "urls"),
                ["media_json"] = ContentJson(data, "media"), ["card_json"] = ContentJson(data, "card"),
                ["article_title"] = data.Text("articleTitle"), ["edit_ids"] = ContentJson(data, "editIds")
            });
        }

        internal void Write(Observation o)
        {
            Author?.Write(o);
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

    private static Action<Observation> Page(JsonElement data, string account, long started)
    {
        var posts = Array(data, "posts").Select(post =>
        {
            var id = Id(post, "id");
            var tweet = post.Has("content") ? Tweet.Parse(id, post.Field("content")) : null;
            return (id, tweet, liked: Flag(post, "liked"), bookmarked: Flag(post, "bookmarked"),
                reposted: Flag(post, "reposted"), inFolder: Flag(post, "inFolder") == true);
        }).ToArray();
        var users = data.Has("users") ? Array(data, "users").Select(User.Parse).ToArray() : [];
        return o =>
        {
            foreach (var user in users) user.Write(o);
            var related = new HashSet<string>();
            foreach (var p in posts)
            {
                var known = Engagement(o, account, p.id, started, p.liked, p.bookmarked, p.reposted);
                if (known || p.inFolder || p.tweet?.Author?.Id == account) related.Add(p.id);
            }
            WriteTweets(o, account, posts.Select(p => p.tweet).OfType<Tweet>(), related);
        };
    }

    private static void WriteTweets(Observation o, string account, IEnumerable<Tweet> tweets, HashSet<string> roots)
    {
        var selected = new HashSet<string>(roots);
        foreach (var t in tweets)
        {
            if (!roots.Contains(t.Id)) continue;
            foreach (var field in new[] { "quoted_id", "in_reply_to_id", "retweet_of_id" })
                if (t.Content[field] is string id) selected.Add(id);
        }
        foreach (var t in tweets)
            if (selected.Contains(t.Id) && (t.Content["retweet_of_id"] == null || t.Author?.Id == account)) t.Write(o);
    }

    private static bool Engagement(Observation o, string account, string id, long started,
        bool? liked, bool? bookmarked, bool? reposted, bool action = false)
    {
        var key = $"{account}/{id}";
        var old = o.Round.GetState("engagement", key);
        if (!action && old == null && liked != true && bookmarked != true && reposted != true) return false;
        var values = new Fields { ["account"] = account, ["post_id"] = id };
        Set("liked", liked);
        Set("bookmarked", bookmarked);
        Set("reposted", reposted);
        o.Patch("engagement", key, new(values));
        return true;

        void Set(string field, bool? value)
        {
            if (value.HasValue && !(old?.FieldAt(field) > Math.Min(started, o.Time))) values[field] = value.Value ? 1L : 0L;
        }
    }

    private static void Folder(Observation o, string account, string id, string name, long started)
    {
        var key = $"{account}/{id}";
        if (o.Round.GetState("folder", key)?.FieldAt("name") > Math.Min(started, o.Time)) return;
        o.Patch("folder", key, new(new Fields { ["account"] = account, ["folder_id"] = id, ["name"] = name }));
    }

    private static void Item(Observation o, string account, string folder, string post, bool present, long started)
    {
        var key = $"{account}/{folder}/{post}";
        if (o.Round.GetState("folder_item", key)?.FieldAt("present") > Math.Min(started, o.Time)) return;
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

    private static Action<Observation> ActionEvent(JsonElement data, string account)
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
                ["post_id"] = post, ["user_id"] = user?.Id, ["folder_id"] = folder }, via: "web");
            user?.Write(o);
            switch (action)
            {
                case "like": case "unlike": case "bookmark": case "unbookmark": case "repost": case "unrepost":
                    Engagement(o, account, post!, o.Time, action is "like" or "unlike" ? action == "like" : null,
                        action is "bookmark" or "unbookmark" ? action == "bookmark" : null,
                        action is "repost" or "unrepost" ? action == "repost" : null, action: true);
                    break;
                case "folder_create": case "folder_rename": Folder(o, account, folder!, name!, o.Time); break;
                case "folder_delete": o.Round.WriteState("folder", $"{account}/{folder}", "gone", o.Time, o.Kind); break;
                case "folder_add": case "folder_remove": Item(o, account, folder!, post!, action == "folder_add", o.Time); break;
            }
            if (post != null)
            {
                var roots = new HashSet<string> { post };
                foreach (var t in tweets)
                    if (t.Author?.Id == account && t.Content["retweet_of_id"] as string == post) roots.Add(t.Id);
                WriteTweets(o, account, tweets, roots);
            }
        };
    }

    private static Action<Observation> ListRead(JsonElement data, string account, long started)
    {
        var list = data.Text("list");
        if (list is not ("likes" or "bookmarks" or "posts" or "folder")) throw Invalid("list");
        var folder = list == "folder" ? Id(data, "folderId") : null;
        var first = data.Flag("firstPage") ?? throw Invalid("firstPage");
        var ids = Array(data, "postIds").Select(p => p.ValueKind == JsonValueKind.String && IsId(p.GetString())
            ? p.GetString()! : throw Invalid("postIds")).ToArray();
        var json = Json(data, "postIds");
        var sync = data.Has("syncId") ? Uuid(data, "syncId") : null;
        return o =>
        {
            o.Round.WriteEvent("list_read", o.Time, new Fields { ["account"] = account, ["list"] = list,
                ["folder_id"] = folder, ["first_page"] = first ? 1L : 0L, ["post_ids"] = json, ["sync_id"] = sync }, via: "web");
            if (folder != null) foreach (var id in ids) Item(o, account, folder, id, true, started);
        };
    }

    private static Action<Observation> Sync(JsonElement data)
    {
        var sync = Uuid(data, "syncId");
        var trigger = data.Text("trigger");
        var result = data.Text("result");
        if (trigger is not ("alarm" or "manual")) throw Invalid("trigger");
        if (result is not ("skipped_no_account" or "skipped_no_window" or "failed" or "anchor_missing" or "anchor_reached" or "empty"))
            throw Invalid("result");
        var start = Number(data, "startedAt");
        var end = Number(data, "endedAt");
        if (end < start) throw Invalid("endedAt");
        long? tab = data.Has("tabId") ? Number(data, "tabId") : null;
        foreach (var url in Array(data, "urls"))
            if (url.ValueKind != JsonValueKind.String || !Https(url.GetString()) ||
                !url.GetString()!.StartsWith("https://x.com/", StringComparison.Ordinal)) throw Invalid("urls");
        var urls = Json(data, "urls");
        return o => o.Round.WriteEvent("sync", o.Time, new Fields {
            ["sync_id"] = sync, ["trigger"] = trigger, ["browser_session"] = o.Session, ["tab_id"] = tab,
            ["started_at"] = start, ["ended_at"] = end, ["urls_json"] = urls, ["result"] = result }, via: "web");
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
            var shape = data.Has("shape") ? Shape(data) : default;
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
        return o => Coverage(o.Round, o.Profile, o.Session, o.Time, evidence, operation!, field, extra);
    }

    internal static void Rejected(SegmentRound round, string profile, string session, JsonElement payload, long at, Exception error)
    {
        if (payload.Field("browserSession") is { ValueKind: JsonValueKind.String } id &&
            id.TryGetGuid(out var original) && original != Guid.Empty) session = original.ToString();
        var kind = payload.Text("kind");
        Coverage(round, profile, session, at, "delivery_rejected", DriftProbe.IsName(kind) ? kind! : "unknown",
            error is InvalidDataException && DriftProbe.IsName(error.Message) ? error.Message : "envelope", "");
    }

    // Run problems are evidence over time: record each once per browser session, not once per collector version.
    private static void Coverage(SegmentRound round, string profile, string session, long at, string evidence,
        string operation, string? field, string extra)
    {
        var key = $"diagnostic:{profile}:{session}:{evidence}:{operation}";
        if (round.GetProgress(key) != null) return;
        round.SetProgress(key, "1");
        var detail = operation + (field == null ? "" : $" field={field}") + extra;
        round.WriteCoverage("x", evidence == "delivery_rejected" ? "delivery" : "web", at, at, evidence, detail);
    }
}
