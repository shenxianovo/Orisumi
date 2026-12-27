using System.Text;
using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using static Orisumi.Collectors.Browser.SiteData;
using Observation = Orisumi.Collectors.Browser.BrowserDatabase.Observation;
using Fields = System.Collections.Generic.Dictionary<string, object?>;

namespace Orisumi.Collectors.Browser;

internal static class BilibiliDatabase
{
    private static readonly Dictionary<string, KindSpec> Kinds = BilibiliSchema.Schema.Kinds.ToDictionary(k => k.Name);

    internal static Action<Observation> Prepare(string kind, JsonElement data)
    {
        var writes = new List<Action<Observation>>();
        if (data.Has("schema"))
            writes.Add(SiteSignals.Signal(data.Field("schema"), Schema, kind == "schema" ? null : "bilibili"));
        if (data.Has("issues"))
            writes.Add(SiteSignals.Signal(data.Field("issues"), items =>
            {
                var issues = items.Elements().Select(Diagnostic).ToArray();
                return o => { foreach (var issue in issues) issue(o); };
            }, "bilibili"));
        switch (kind)
        {
            case "schema" when data.Has("schema"): break;
            case "diagnostic": writes.Add(Diagnostic(data)); break;
            case "observation" or "playback":
                var account = Id(data, "account");
                void Rows(string field, Func<JsonElement, Action<Observation>> parse)
                {
                    if (data.Has(field)) writes.AddRange(Array(data, field).Select(parse));
                }
                Rows("users", r => State("user", r, Id(r, "mid")));
                Rows("media", r => State("media", r, Media(r)));
                Rows("parts", r => State("part", r, Id(r, "cid")));
                if (kind == "playback")
                {
                    writes.Add(Playback(data, account));
                    break;
                }
                var started = Number(data, "startedAt");
                var operation = data.Text("operation");
                if (!DriftProbe.IsName(operation)) throw Invalid("operation");
                Rows("history", r => History(r, account, started));
                Rows("engagements", r => Engagement(r, account, started));
                Rows("folders", r => Folder(r, account, started));
                Rows("items", r => Membership(r, account, started, folder: true, operation == "x.v3.fav.resource.deal"));
                Rows("follows", r => Membership(r, account, started, folder: false, operation is "x.relation.modify" or "pgc.web.follow.add"));
                Rows("comments", Comment);
                Rows("messages", r => Message(r, account));
                Rows("actions", r => ActionEvent(r, account, operation, started));
                if (data.Has("list") && Flag(data, "invisible") != true) writes.Add(ListRead(data, account, started));
                break;
            default: throw Invalid("kind");
        }

        // Parse the complete response before opening the write transaction.
        return o => { foreach (var write in writes) write(o); };
    }

    private static bool Key(string? key, string type)
    {
        if (key == null) return false;
        var split = key.IndexOf(':');
        if (split < 1 || !IsId(key[(split + 1)..])) return false;
        var prefix = key[..split];
        return type switch
        {
            "media" => prefix is "av" or "ep" or "pgc" or "cv" || prefix.StartsWith("fav", StringComparison.Ordinal) && IsId(prefix[3..]),
            "target" => prefix is "mid" or "pgc",
            "history" => prefix != "live" && DriftProbe.IsName(prefix),
            _ => prefix == type
        };
    }

    private static string Media(JsonElement data) => data.Text("media_key") is string key && Key(key, "media") ? key : throw Invalid("media_key");

    // Only fields declared by this kind enter SQLite. The account and session
    // always come from the enclosing observation, never from an item in a list.
    private static Fields Project(string kind, JsonElement data, string? account = null)
    {
        var values = new Fields();
        if (account != null) values["account"] = account;
        foreach (var field in Kinds[kind].Fields)
        {
            var name = field.Name;
            if (name is "account" or "browser_session" or "identity_candidates_json" || name == "started_at" && kind != "playback") continue;
            if (name == "tags_json")
            {
                if (!data.Has("tags")) continue;
                if (Array(data, "tags").Any(t => t.ValueKind != JsonValueKind.String)) throw Invalid("tags");
                values[name] = Json(data, "tags");
                continue;
            }
            if (!field.NotNull && !data.Has(name)) continue;
            values[name] = name switch
            {
                "media_key" => Media(data),
                "target" => data.Text(name) is string target && Key(target, "target") ? target : throw Invalid(name),
                "root_id" or "parent_id" when data.Text(name) == "" => "",
                "mid" or "author_id" or "season_id" or "cid" or "oid" or "folder_id" or "comment_id" or "rpid"
                    or "root_id" or "parent_id" or "sender_id" or "message_id" or "source_id" or "target_id" => Id(data, name),
                "play_id" => Uuid(data, name),
                "bvid" when kind == "playback" => data.Text(name) is string bv && IsBvid(bv) ? bv : throw Invalid(name),
                "identity_issue" => data.Text(name) switch
                {
                    "bv_unmapped" or "missing_video" or "missing_part" or "previous_source" or "video_conflict"
                        or "part_conflict" or "duration_mismatch" => data.Text(name),
                    _ => throw Invalid(name)
                },
                "rate" => data.Field(name) is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var rate)
                    && double.IsFinite(rate) && rate > 0 ? rate : throw Invalid(name),
                "finished" or "liked" or "favorited" or "private" or "present" or "following" or "muted" or "visible"
                    => (Flag(data, name) ?? throw Invalid(name)) ? 1L : 0L,
                "coins" => Number(data, name) is <= 2 and var coins ? coins : throw Invalid(name),
                _ when field.SqlType == "INTEGER" => Number(data, name),
                _ => data.Text(name) is string s && Encoding.UTF8.GetByteCount(s) <= 100 * 1024 ? s : throw Invalid(name)
            };
        }
        return values;
    }

    private static Action<Observation> State(string kind, JsonElement row, string key, string? account = null)
    {
        var values = Project(kind, row, account);
        return o => o.Patch(kind, key, new(values));
    }

    private static Action<Observation> History(JsonElement row, string account, long started)
    {
        var business = row.Text("business");
        if (!DriftProbe.IsName(business) || business == "live") throw Invalid("business");
        var key = $"{account}/{business}:{Id(row, "oid")}";
        var viewed = Number(row, "viewed_at");
        var values = Project("history_item", row, account);
        return o =>
        {
            // history_item does not carry. Keep the full ordering cursor across segments.
            var marker = "viewed:" + key;
            if (o.Round.GetProgress(marker) is string last)
            {
                using var cursor = JsonDocument.Parse(last);
                var previous = cursor.RootElement;
                var order = (previous[0].GetInt64(), previous[1].GetInt64(), previous[2].GetInt64());
                if ((viewed, started, o.Time).CompareTo(order) < 0) return;
            }
            o.Round.SetProgress(marker, FormattableString.Invariant($"[{viewed},{started},{o.Time}]"));
            var noPosition = values.GetValueOrDefault("finished") is 1L && !values.ContainsKey("progress_ms");
            o.Patch("history_item", key, new(values, noPosition ? ["progress_ms"] : null));
        };
    }

    private static Action<Observation> Engagement(JsonElement row, string account, long started)
    {
        var media = Media(row);
        var key = $"{account}/{media}";
        var values = Project("engagement", row, account);
        var attention = Flag(row, "attention");
        var delta = row.Has("coin_delta") ? Number(row, "coin_delta") : 0;
        if (delta > 2 || delta > 0 && values.ContainsKey("coins")) throw Invalid("coin_delta");
        return o =>
        {
            var request = Request.From(o, started);
            var sample = new Sample(o, "engagement", key, request, new() { ["account"] = account, ["media_key"] = media });
            foreach (var field in new[] { "liked", "favorited", "coined_at" })
                if (values.TryGetValue(field, out var value)) sample.Set(field, value);
            var previous = sample.Previous?.Values.GetValueOrDefault("coins") as long?;
            if (delta > 0)
            {
                if (previous is long count) sample.Set("coins", Math.Min(2L, count + delta));
                else request.AcceptCursor(o, "coin-delta:" + key, advance: true);
            }
            else if (values.TryGetValue("coins", out var total) &&
                (previous.HasValue || request.AcceptCursor(o, "coin-delta:" + key)))
                sample.Set("coins", total);
            sample.Save();
            if (attention.HasValue && o.Round.GetState("media", media)?.Values.GetValueOrDefault("author_id") is string author)
                WriteMembership(o, new Fields { ["account"] = account, ["target"] = "mid:" + author,
                    ["following"] = attention.Value ? 1L : 0L }, $"{account}/mid:{author}", started, folder: false);
        };
    }

    private static Action<Observation> Folder(JsonElement row, string account, long started)
    {
        var key = $"{account}/{Id(row, "folder_id")}";
        var values = Project("folder", row, account);
        return o =>
        {
            var sample = new Sample(o, "folder", key, Request.From(o, started),
                new() { ["account"] = account, ["folder_id"] = values["folder_id"] });
            foreach (var field in new[] { "name", "private" })
                if (values.TryGetValue(field, out var value)) sample.Set(field, value);
            sample.Save();
        };
    }

    private static Action<Observation> Membership(JsonElement row, string account, long started, bool folder, bool action)
    {
        var values = Project(folder ? "folder_item" : "follow", row, account);
        if (!values.ContainsKey(folder ? "present" : "following") || !folder && !values.ContainsKey("target")) throw Invalid("membership");
        var key = folder ? $"{account}/{Id(row, "folder_id")}/{Media(row)}" : $"{account}/{values["target"]}";
        return o => WriteMembership(o, values, key, started, folder, action);
    }

    private static void WriteMembership(Observation o, Fields values, string key, long started, bool folder, bool action = false)
    {
        var (kind, field, time) = folder ? ("folder_item", "present", "favorited_at") : ("follow", "following", "followed_at");
        var identity = new Fields(values);
        identity.Remove(field);
        identity.Remove(time);
        var sample = new Sample(o, kind, key, Request.From(o, started), identity);
        var present = values[field] is 1L;
        var knownMember = sample.Previous?.Values.GetValueOrDefault(field) is 1L;
        var accepted = sample.Set(field, values[field]);
        // An explicit addition starts a new membership even if a removal on
        // another device was never observed. A list lacking the time does not.
        if (present && values.TryGetValue(time, out var sourceTime)) sample.Set(time, sourceTime);
        else if (accepted && (action || !present || !knownMember)) sample.Set(time, null, isUnknown: present);
        sample.Save();
    }

    private static Action<Observation> Comment(JsonElement row)
    {
        var id = Id(row, "rpid");
        var values = Project("comment", row);
        return o =>
        {
            if (o.Round.GetProgress("deleted:" + id) == null) o.Patch("comment", id, new(values));
        };
    }

    private static Action<Observation> Message(JsonElement row, string account)
    {
        var kind = row.Text("kind");
        if (kind is not ("reply" or "at")) throw Invalid("kind");
        return State("inbox_message", row, $"{account}/{kind}/{Id(row, "message_id")}", account);
    }

    private static Action<Observation> ActionEvent(JsonElement row, string account, string operation, long started)
    {
        var values = Project("action", row, account);
        values["started_at"] = started;
        var action = row.Text("action");
        var valid = action switch
        {
            "like" or "unlike" or "coin" => values.ContainsKey("media_key"),
            "favorite" when operation == "x.web-interface.archive.like.triple" => values.ContainsKey("media_key"),
            "favorite" or "unfavorite" => values.ContainsKey("media_key") && values.ContainsKey("folder_id"),
            "follow" or "unfollow" => Key(row.Text("target"), "mid"),
            "follow_season" or "unfollow_season" => Key(row.Text("target"), "pgc"),
            "comment" or "reply" or "comment_delete" => values.ContainsKey("comment_id"),
            _ => false
        };
        if (!valid) throw Invalid("action");
        return o =>
        {
            o.Round.WriteEvent("action", o.Time, values, via: "web");
            if (action != "comment_delete") return;
            var id = (string)values["comment_id"]!;
            o.Round.SetProgress("deleted:" + id, "1");
            o.Round.WriteState("comment", id, "gone", o.Time, o.Kind);
        };
    }

    private static Action<Observation> ListRead(JsonElement data, string account, long started)
    {
        var list = data.Text("list");
        if (list is not ("history" or "folders" or "folder" or "likes" or "coins" or "seasons" or "followings" or "reply" or "at"))
            throw Invalid("list");
        var folder = list == "folder" ? Id(data, "folderId") : null;
        foreach (var item in Array(data, "keys"))
        {
            var key = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (!(list switch
            {
                "history" => Key(key, "history"),
                "folder" or "likes" or "coins" => Key(key, "media"),
                "seasons" => Key(key, "pgc"),
                "followings" => Key(key, "mid"),
                _ => IsId(key)
            })) throw Invalid("keys");
        }
        var keys = Json(data, "keys");
        var first = Flag(data, "firstPage") ?? throw Invalid("firstPage");
        var sync = data.Has("syncId") ? Uuid(data, "syncId") : null;
        return o => o.Round.WriteEvent("list_read", o.Time, new Fields {
            ["account"] = account, ["list"] = list, ["folder_id"] = folder, ["first_page"] = first ? 1L : 0L,
            ["keys_json"] = keys, ["sync_id"] = sync, ["started_at"] = started }, via: "web");
    }

    private static bool IsBvid(string? value) => value is { Length: 12 } && value.StartsWith("BV", StringComparison.Ordinal)
        && value.All(char.IsAsciiLetterOrDigit);

    // Candidates are optional evidence. A malformed attachment must neither
    // discard the playback nor carry arbitrary page parameters into the store.
    private static string? Candidates(JsonElement data)
    {
        if (data.Field("candidates") is not { ValueKind: JsonValueKind.Object } candidates) return null;
        var json = candidates.GetRawText();
        if (Encoding.UTF8.GetByteCount(json) > 4096) return null;
        foreach (var source in candidates.EnumerateObject())
        {
            var (name, value) = (source.Name, source.Value);
            if (name is "duration_ms" or "expected_ms")
            {
                if (!Positive(value)) return null;
                continue;
            }
            if (name is not ("route" or "initial" or "detail" or "click" or "player" or "stream" or "prefetch" or "heartbeat")
                || value.ValueKind != JsonValueKind.Object) return null;
            foreach (var field in value.EnumerateObject())
            {
                var (key, item) = (field.Name, field.Value);
                var valid = key switch
                {
                    "aid" or "ep" or "cid" => item.ValueKind == JsonValueKind.String && IsId(item.GetString()),
                    "bvid" => item.ValueKind == JsonValueKind.String && IsBvid(item.GetString()),
                    "page" => Positive(item),
                    _ => false
                };
                if (!valid) return null;
            }
        }
        return json;

        static bool Positive(JsonElement item) => item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var n) && n > 0;
    }

    private static Action<Observation> Playback(JsonElement data, string account)
    {
        var values = Project("playback", data, account);
        if (data.Text("end") is not ("pause" or "seek" or "rate" or "muted" or "visibility" or "source" or "ended" or "leave" or "lost"))
            throw Invalid("end");
        if (Number(data, "ended_at") < Number(data, "started_at")) throw Invalid("ended_at");
        var issue = data.Text("identity_issue");
        if (issue != null && Candidates(data) is string candidates) values["identity_candidates_json"] = candidates;
        return o =>
        {
            values["browser_session"] = o.Session;
            o.Round.WriteEvent("playback", o.Time, values, via: "web");
            if (issue != null)
                new DriftProbe(o.Round, "playback", observedAt: o.Time).Broken("identity_unresolved." + issue, value: "playback");
        };
    }

    private static Action<Observation> Schema(JsonElement schema)
    {
        var variants = Array(schema, "variants").Select(item =>
        {
            var path = item.Text("path");
            var value = item.Text("value");
            if (path == null || !DriftSchemas.Bilibili.Paths.Contains(path)) throw Invalid("path");
            if (!DriftProbe.IsName(value)) throw Invalid("value");
            return (path, value, shape: SiteSignals.Shape(item));
        }).ToArray();
        return o =>
        {
            foreach (var (path, value, shape) in variants)
                new DriftProbe(o.Round, value, observedAt: o.Time).Variant(path, value, shape);
        };
    }

    private static Action<Observation> Diagnostic(JsonElement data)
    {
        var evidence = data.Text("evidence");
        var reason = data.Text("reason");
        var operation = data.Text("operation") ?? (reason == "hook" ? "hook" : null);
        var field = data.Text("field");
        if (!DriftProbe.IsName(operation) || field != null && !DriftProbe.IsName(field)) throw Invalid("diagnostic");
        if (evidence == "schema_broken")
        {
            if (reason is not ("hook" or "invalid_json" or "schema_mismatch" or "player_not_found"))
                throw Invalid("reason");
            var path = field == null ? reason : $"{reason}.{field}";
            return o => new DriftProbe(o.Round, operation, observedAt: o.Time).Broken(path, value: reason == "hook" ? null : operation);
        }
        if (evidence is not ("http_error" or "action_failed" or "hook_silent" or "account_unresolved" or "account_mismatch"
            or "sync_failed" or "risk_blocked" or "delivery_rejected")) throw Invalid("evidence");
        var extra = "";
        if (data.Has("codes"))
        {
            var codes = Array(data, "codes").Select(c => c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? n : throw Invalid("codes"));
            extra = " codes=" + string.Join(",", codes);
        }
        return o => SiteSignals.Coverage(o.Round, "bilibili", o.Profile, o.Session, o.Time, evidence, operation, field, extra);
    }
}
