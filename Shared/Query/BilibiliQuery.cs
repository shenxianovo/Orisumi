using Orisumi.Core;

namespace Orisumi.Query;

public sealed class BilibiliQuery
{
    public sealed record Watch(string Key, string? Business, long? Page, long? DurationMs, long? ProgressMs, bool Finished, string? Client);
    public sealed record Comment(string? Author, string? Text);
    public sealed record Activity(string Device, string Kind, string Account, string? MediaKey, string? Title, string? Url,
        string? Author, Watch? Watch = null, string? Text = null, Comment? To = null, string? Type = null, string? From = null,
        string? Post = null, long? After = null, long? Coins = null, string? Folder = null)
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
            !facts.Wants("comment") && !facts.Wants("received")) yield break;
        var reader = new BilibiliQuery(facts);
        if (facts.Wants("watch")) foreach (var item in reader.Watches()) yield return item;
        if (facts.Wants("comment") || facts.Wants("received")) foreach (var item in reader.Messages()) yield return item;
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
            foreach (var patch in group)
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
                    if (current.Number(time) is long at) yield return (current, at);
                }
                current = patch;
            }
            if (current?.Number(time) is long last) yield return (current, last);
        }
    }

    private IEnumerable<Event<Activity>> Watches()
    {
        var parts = facts.Details("part", "page", "duration_ms");
        var history = facts.Rows("history_item", "business", "media_key", "cid", "page", "viewed_at", "progress_ms", "finished", "device_type");
        // Devices can report the same progress. Keep its earliest observation and every distinct viewed time.
        var revisions = Revisions(history, "viewed_at").Where(r => facts.Range.Contains(r.At))
            .GroupBy(r => (r.Row.Key, r.At)).Select(group => group.MinBy(r => r.Row.At));
        foreach (var (row, at) in revisions)
        {
            var key = row.Text("media_key");
            var part = row.Text("cid") is string cid ? parts.GetValueOrDefault(cid) : null;
            var duration = part?.Number("duration_ms") ?? (key == null ? null : media.GetValueOrDefault(key)?.Number("duration_ms"));
            var client = row.Number("device_type") switch
            {
                1 or 3 or 5 or 7 => "phone", 2 => "web", 4 or 6 => "pad", 33 => "tv", null => null, var n => $"unknown:{n}"
            };
            var watch = new Watch(row.Key, row.Text("business"), row.Number("page") ?? part?.Number("page"), duration,
                row.Number("progress_ms"), row.Number("finished") == 1, client);
            yield return new(at, Item(row, "watch", row.Key.Split('/')[0], key) with { Watch = watch }, row.Stamp);
        }
    }

    private IEnumerable<Event<Activity>> Messages()
    {
        var comments = facts.Details("comment", "media_key", "author_id", "created_at", "text", "parent_id");
        if (facts.Wants("comment"))
        {
            var accounts = facts.Accounts();
            foreach (var row in comments.Values)
            {
                if (row.Number("created_at") is not long at || !facts.Range.Contains(at) ||
                    row.Text("author_id") is not string account || !accounts.Contains(account)) continue;
                var parent = row.Text("parent_id") is string id ? comments.GetValueOrDefault(id) : null;
                yield return new(at, Item(row, "comment", account, row.Text("media_key")) with
                {
                    Text = row.Text("text"),
                    To = parent == null ? null : new(Name(parent.Text("author_id")), parent.Text("text"))
                }, row.Stamp);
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

    private IEnumerable<Event<Activity>> Engagements()
    {
        var actions = facts.Rows("action", "account", "action", "media_key", "folder_id", "coins").ToArray();
        var engagements = facts.Rows("engagement", "liked", "coins", "coined_at").ToArray();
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
            var records = new List<Record>();
            foreach (var (row, at) in Revisions(facts.Rows("folder_item", "favorited_at"), "favorited_at"))
            {
                var key = row.Key.Split('/');
                records.Add(new(row, at, key[0], key[2], key[1], null));
            }
            foreach (var item in WithActions(records, actions, "favorite"))
                yield return new(item.At, Item(item.Row, "favorite", item.Account, item.Media) with
                {
                    Folder = folders.GetValueOrDefault($"{item.Account}/{item.Folder}")?.Text("name")
                }, item.Row.Stamp);
        }
    }

    private sealed record Record(SiteRow Row, long At, string Account, string Media, string? Folder, long? Coins);

    private IEnumerable<Record> WithActions(List<Record> records, SiteRow[] actions, string kind)
    {
        var pending = actions.Where(r => r.Text("action") == kind || r.Text("action") == "triple")
            .Select(r => new Record(r, r.At, r.Text("account")!, r.Text("media_key")!, r.Text("folder_id"), r.Number("coins")))
            .DistinctBy(r => (r.Account, r.Media, r.Folder, r.At)).GroupBy(r => (r.Account, r.Media))
            .ToDictionary(g => g.Key, g => g.OrderBy(a => a.At).ToList());
        // The next list supplies the site's timestamp for an acknowledged action. A triple has no folder ID,
        // and the same video may sit in another folder for months, so the two times must agree.
        foreach (var item in records.OrderBy(r => r.Row.At).DistinctBy(r => (r.Account, r.Media, r.Folder, r.At)))
        {
            if (pending.TryGetValue((item.Account, item.Media), out var candidates) &&
                candidates.LastOrDefault(a => a.At <= item.Row.At && Math.Abs(a.At - item.At) < 600_000 && (a.Folder == null || a.Folder == item.Folder)) is { } action)
            {
                candidates.Remove(action);
                if (facts.Range.Contains(item.At)) yield return item with { Row = action.Row, Coins = item.Coins ?? action.Coins };
            }
            else if (facts.Range.Contains(item.At)) yield return item;
        }
        foreach (var action in pending.Values.SelectMany(list => list))
            if (facts.Range.Contains(action.At)) yield return action;
    }
}
