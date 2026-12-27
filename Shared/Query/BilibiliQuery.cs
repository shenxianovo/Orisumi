using Orisumi.Core;

namespace Orisumi.Query;

public sealed class BilibiliQuery
{
    public sealed record Watch(string Key, string? Business, long? Page, long? DurationMs, long? ProgressMs, bool Finished, string? Client);
    public sealed record Comment(string? Author, string? Text);
    public sealed record Activity(string? Device, string Kind, string Account, string? MediaKey, string? Title, string? Url,
        string? Author, Watch? Watch = null, string? Text = null, Comment? To = null, string? Type = null, string? From = null,
        string? Post = null, long? After = null, long? Coins = null, string? Folder = null, string? Target = null)
    {
        public string Summary => EventText.Summary(Text ?? Title ?? MediaKey ?? Kind);
    }

    private readonly SiteFacts facts;
    private readonly Dictionary<string, SiteRow> media, users;

    private BilibiliQuery(SiteFacts facts)
    {
        this.facts = facts;
        media = facts.Details("media", "title", "author_id", "duration_ms", "bvid");
        users = facts.Details("user", "name");
    }

    public static IEnumerable<Event<Activity>> Read(Store store, QueryRange range) =>
        SiteFacts.Read<Activity>(store, range, "bilibili", Read);

    internal static IEnumerable<Event<Activity>> Read(SiteFacts facts)
    {
        if (!facts.Wants("watch") && !facts.Wants("like") && !facts.Wants("coin") && !facts.Wants("favorite") &&
            !facts.Wants("follow") && !facts.Wants("unfollow") && !facts.Wants("comment") && !facts.Wants("received")) yield break;
        var reader = new BilibiliQuery(facts);
        if (facts.Wants("watch")) foreach (var item in reader.Watches()) yield return item;
        if (facts.Wants("comment") || facts.Wants("received")) foreach (var item in reader.Messages()) yield return item;
        if (facts.Wants("follow") || facts.Wants("unfollow")) foreach (var item in reader.Follows()) yield return item;
        if (facts.Wants("like") || facts.Wants("coin") || facts.Wants("favorite"))
            foreach (var item in reader.Engagements()) yield return item;
    }

    private string? Name(string? id) => id == null ? null : users.GetValueOrDefault(id)?.Text("name");

    private Activity Item(SiteRow row, string kind, string account, string? key)
    {
        var item = key == null ? null : media.GetValueOrDefault(key);
        var title = item?.Text("title") ?? row.Text("title");
        var url = key?.Split(':') switch
        {
            ["av", var aid] => "https://www.bilibili.com/video/" + (item?.Text("bvid") ?? "av" + aid),
            ["ep", var ep] => "https://www.bilibili.com/bangumi/play/ep" + ep,
            ["cv", var cv] => "https://www.bilibili.com/read/cv" + cv,
            _ => null
        };
        return new(row.Device, kind, account, key, title, url, Name(item?.Text("author_id")));
    }

    // Sparse edits without a new business time complete the same record, keeping its first address.
    private static IEnumerable<(SiteRow Row, long At)> Revisions(IEnumerable<SiteRow> rows, string time)
    {
        foreach (var group in rows.GroupBy(r => (r.Stamp.Ref.Stream, r.Key)))
        {
            SiteRow? current = null;
            foreach (var patch in group.Where(r => !r.Confirmation))
            {
                var fields = patch.Fields;
                if (current != null)
                {
                    foreach (var (name, value) in current.Fields) fields.TryAdd(name, value);
                    if (current.Number(time) == patch.Number(time))
                    {
                        current = current with { Fields = fields };
                        continue;
                    }
                    if (!current.Baseline && current.Number(time) is long at) yield return (current, at);
                }
                current = patch;
            }
            if (current?.Number(time) is long last && !current.Baseline) yield return (current, last);
        }
    }

    private IEnumerable<Event<Activity>> Watches()
    {
        var parts = facts.Details("part", "page", "duration_ms");
        var history = facts.Rows("history_item", "business", "media_key", "cid", "page", "viewed_at", "progress_ms", "finished", "device_type");
        // Devices can report the same progress. Keep its earliest observation and every distinct viewed time.
        var revisions = Revisions(history, "viewed_at").Where(r => facts.Range.Contains(r.At))
            .GroupBy(r => (r.Row.Key, r.At));
        foreach (var group in revisions)
        {
            var (row, at) = group.MinBy(r => r.Row.At);
            var key = row.Text("media_key");
            var part = row.Text("cid") is string cid ? parts.GetValueOrDefault(cid) : null;
            var duration = part?.Number("duration_ms") ?? (key == null ? null : media.GetValueOrDefault(key)?.Number("duration_ms"));
            var client = row.Number("device_type") switch
            {
                1 or 3 or 5 or 7 => "phone", 2 => "web", 4 or 6 => "pad", 33 => "tv", null => null, var n => $"unknown:{n}"
            };
            var watch = new Watch(row.Key, row.Text("business"), row.Number("page") ?? part?.Number("page"), duration,
                row.Number("progress_ms"), row.Number("finished") == 1, client);
            yield return new(at, Item(row, "watch", row.Key.Split('/')[0], key) with { Watch = watch },
                row.Stamp.WithObservations(group.Select(r => r.Row.Stamp)));
        }
    }

    private IEnumerable<Event<Activity>> Messages()
    {
        var comments = facts.Details("comment", "media_key", "author_id", "created_at", "text", "parent_id");
        if (facts.Wants("comment"))
        {
            var accounts = facts.Accounts();
            var actions = facts.Rows("action", "account", "action", "comment_id")
                .Where(r => r.Text("action") is "comment" or "reply")
                .ToLookup(r => (r.Text("account"), r.Text("comment_id")));
            foreach (var row in comments.Values)
            {
                if (row.Number("created_at") is not long at || !facts.Range.Contains(at) ||
                    row.Text("author_id") is not string account || !accounts.Contains(account)) continue;
                var parent = row.Text("parent_id") is string id ? comments.GetValueOrDefault(id) : null;
                var evidence = actions[(account, row.Key)].OrderBy(r => r.At).ToArray();
                yield return new(at, Item(row, "comment", account, row.Text("media_key")) with
                {
                    Device = evidence.FirstOrDefault()?.Device, Text = row.Text("text"),
                    To = parent == null ? null : new(Name(parent.Text("author_id")), parent.Text("text"))
                }, row.Stamp.WithObservations(evidence.Select(r => r.Stamp)));
            }
        }
        if (!facts.Wants("received")) yield break;
        foreach (var row in facts.Details("inbox_message", "happened_at", "media_key", "kind", "sender_id",
                     "source_text", "target_text", "target_id", "title").Values)
        {
            if (row.Number("happened_at") is not long at || !facts.Range.Contains(at)) continue;
            var reply = row.Text("kind") == "reply";
            var post = row.Text("target_text") ?? (row.Text("target_id") is string id ? comments.GetValueOrDefault(id)?.Text("text") : null);
            yield return new(at, Item(row, "received", row.Key.Split('/')[0], row.Text("media_key")) with
            {
                Type = reply ? "reply" : "mention", Text = row.Text("source_text"),
                From = Name(row.Text("sender_id")), Post = reply ? post : null
            }, row.Stamp);
        }
    }

    private IEnumerable<Event<Activity>> Follows()
    {
        var actions = facts.Rows("action", "account", "action", "target", "started_at")
            .Where(r => r.Text("action") is "follow" or "unfollow" or "follow_season" or "unfollow_season")
            .Where(r => r.Text("target") != null).ToArray();
        Activity Follow(SiteRow row, string kind, string account, string target)
        {
            var user = target.StartsWith("mid:", StringComparison.Ordinal);
            var title = user ? Name(target[4..]) : media.GetValueOrDefault(target)?.Text("title");
            var url = user ? "https://space.bilibili.com/" + target[4..] :
                target.StartsWith("pgc:", StringComparison.Ordinal) ? "https://www.bilibili.com/bangumi/play/ss" + target[4..] : null;
            return new(row.Device, kind, account, user ? null : target, title ?? target, url, user ? title : null, Target: target);
        }
        if (facts.Wants("unfollow"))
        foreach (var row in actions.Where(r => r.Text("action")!.StartsWith("un", StringComparison.Ordinal) && facts.Range.Contains(r.At)))
            yield return new(row.At, Follow(row, "unfollow", row.Text("account")!, row.Text("target")!), row.Stamp);
        if (!facts.Wants("follow")) yield break;
        foreach (var item in Memberships("follow", "following", "followed_at", "follow", actions))
            yield return new(item.At, Follow(item.Row, "follow", item.Account, item.Media) with { After = item.After }, item.Row.Stamp);
    }

    // Use the service time when available. A flag alone only dates a reappearance after a known removal.
    private IEnumerable<Record> Memberships(string table, string flag, string time, string kind, SiteRow[] actions)
    {
        var points = facts.Points(table, flag, time).ToArray();
        var records = new List<Record>();
        var timed = new HashSet<(FactRef, long)>();
        var signals = new List<SiteFacts.Signal>();
        foreach (var row in points)
        {
            var key = row.Key.Split('/');
            var value = row.Number(flag);
            if (value != 0 && !row.Baseline && !row.Confirmation && row.Number(time) is long at)
            {
                records.Add(new(row, at, key[0], key[^1], key.Length == 3 ? key[1] : null, null));
                timed.Add((row.Stamp.Ref, row.At));
            }
            if (value != null || row.Number(time) != null)
                signals.Add(new(row, key[0], kind, row.Key, value != 0));
        }
        foreach (var row in actions)
        {
            var action = row.Text("action")!;
            if (action != kind && action != "un" + kind && !(kind == "follow" && action is "follow_season" or "unfollow_season")) continue;
            var account = row.Text("account")!;
            var key = kind == "follow" ? $"{account}/{row.Text("target")}" : $"{account}/{row.Text("folder_id")}/{row.Text("media_key")}";
            signals.Add(new(row, account, kind, key, !action.StartsWith("un", StringComparison.Ordinal), Action: true));
        }
        foreach (var (row, account, _, key, after) in facts.Reactions(signals))
        {
            if (after == null || row.Stamp.Observations.Any(s => timed.Contains((s.Ref, s.At)))) continue;
            var parts = key.Split('/');
            records.Add(new(row, row.At, account, parts[^1], parts.Length == 3 ? parts[1] : null, null, after));
        }
        var removals = signals.Where(s => !s.Present).ToLookup(s => s.Id, s => s.Row);
        return WithActions(records, actions, kind, removals);
    }

    // Old triple responses could succeed only in part. Require evidence from that same delivery.
    private IEnumerable<SiteRow> Actions(IEnumerable<SiteRow> engagements)
    {
        ILookup<(string Stream, long Run, long At, string Key), SiteRow>? evidence = null;
        foreach (var row in facts.Rows("action", "account", "action", "media_key", "folder_id", "coins", "started_at"))
        {
            if (row.Text("action") != "triple") { yield return row; continue; }
            evidence ??= engagements.Where(e => !e.Baseline).ToLookup(e => (e.Stamp.Ref.Stream, e.Run, e.At, e.Key));
            var key = $"{row.Text("account")}/{row.Text("media_key")}";
            var same = evidence[(row.Stamp.Ref.Stream, row.Run, row.At, key)];
            foreach (var (action, field) in new[] { ("like", "liked"), ("coin", "coins"), ("favorite", "favorited") })
            {
                var state = same.FirstOrDefault(e => e.Number(field) > 0);
                if (state == null && !(action == "coin" && row.Number("coins") > 0)) continue;
                var fields = new Dictionary<string, object?>(row.Fields) { ["action"] = action };
                if (action == "coin") fields["coins"] = row.Number("coins") ?? state?.Number(field);
                yield return row with { Fields = fields, Stamp = state == null ? row.Stamp : row.Stamp.WithObservations([state.Stamp]) };
            }
        }
    }

    private IEnumerable<Event<Activity>> Engagements()
    {
        var engagements = facts.Points("engagement", "liked", "coins", "coined_at", "favorited").ToArray();
        var actions = Actions(engagements).ToArray();
        if (facts.Wants("like"))
        foreach (var (row, account, kind, id, after) in facts.Reactions(actions, engagements))
            yield return new(row.At, Item(row, kind, account, id) with { After = after }, row.Stamp);
        if (facts.Wants("coin"))
        {
            var records = new List<Record>();
            foreach (var (row, at) in Revisions(engagements, "coined_at"))
            {
                var key = row.Key.Split('/');
                records.Add(new(row, at, key[0], key[1], null, row.Number("coins")));
            }
            foreach (var item in WithActions(records, actions, "coin"))
                yield return new(item.At, Item(item.Row, "coin", item.Account, item.Media) with { Coins = item.Coins }, item.Row.Stamp);
        }
        if (facts.Wants("favorite"))
        {
            var folders = facts.Details("folder", "name");
            foreach (var item in Memberships("folder_item", "present", "favorited_at", "favorite", actions))
                yield return new(item.At, Item(item.Row, "favorite", item.Account, item.Media) with
                {
                    After = item.After, Folder = folders.GetValueOrDefault($"{item.Account}/{item.Folder}")?.Text("name")
                }, item.Row.Stamp);
        }
    }

    private sealed record Record(SiteRow Row, long At, string Account, string Media, string? Folder, long? Coins, long? After = null);

    private IEnumerable<Record> WithActions(List<Record> records, SiteRow[] actions, string kind,
        ILookup<string, SiteRow>? removals = null)
    {
        static (long Started, long Observed) Order(SiteRow row) => (row.Started, row.At);
        bool Matches(Record action, Record item)
        {
            if (action.Folder != null && action.Folder != item.Folder || Math.Abs(action.At - item.At) >= 600_000) return false;
            var start = Order(action.Row);
            var end = Order(item.Row);
            if (start.CompareTo(end) > 0) return false;
            // The same object may reappear within minutes of an explicit removal.
            return removals == null || !removals[item.Row.Key].Any(r => start.CompareTo(Order(r)) < 0 && Order(r).CompareTo(end) <= 0);
        }

        var pending = actions.Where(r => r.Text("action") == kind || kind == "follow" && r.Text("action") == "follow_season")
            .Select(r => new Record(r, r.At, r.Text("account")!, r.Text(kind == "follow" ? "target" : "media_key")!, r.Text("folder_id"), r.Number("coins")))
            .DistinctBy(r => (r.Account, r.Media, r.Folder, r.Row.Started, r.At)).GroupBy(r => (r.Account, r.Media))
            .ToDictionary(g => g.Key, g => g.OrderBy(a => Order(a.Row)).ToList());
        // The next list supplies the site's timestamp for an acknowledged action. A triple has no folder ID,
        // and the same video may sit in another folder for months, so the two times must agree.
        foreach (var group in records.OrderBy(r => r.Row.At).GroupBy(r => (r.Account, r.Media, r.Folder, r.At)))
        {
            var item = group.First();
            var sources = group.Select(r => r.Row.Stamp);
            item = item with { Row = item.Row with { Stamp = item.Row.Stamp.WithObservations(sources) } };
            if (pending.TryGetValue((item.Account, item.Media), out var candidates) &&
                candidates.LastOrDefault(a => Matches(a, item)) is { } action)
            {
                candidates.Remove(action);
                if (facts.Range.Contains(item.At)) yield return item with
                {
                    Row = action.Row with { Stamp = action.Row.Stamp.WithObservations([item.Row.Stamp]) },
                    Coins = action.Coins ?? item.Coins, After = null
                };
            }
            else if (facts.Range.Contains(item.At)) yield return item;
        }
        foreach (var action in pending.Values.SelectMany(list => list))
            if (facts.Range.Contains(action.At)) yield return action;
    }
}
