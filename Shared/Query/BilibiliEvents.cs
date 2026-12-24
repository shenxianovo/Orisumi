using System.Text.Json.Nodes;

namespace Orisumi.Query;

internal sealed class BilibiliEvents(SiteFacts facts)
{
    private readonly Dictionary<string, SiteRow> media = facts.Details("media", "title", "author_id", "duration_ms", "bvid");
    private readonly Dictionary<string, SiteRow> users = facts.Details("user", "name");

    internal static void Read(SiteFacts facts)
    {
        if (!facts.Wants("watch") && !facts.Wants("like") && !facts.Wants("coin") && !facts.Wants("favorite") &&
            !facts.Wants("comment") && !facts.Wants("received")) return;
        var reader = new BilibiliEvents(facts);
        if (facts.Wants("watch")) reader.Watches();
        if (facts.Wants("comment") || facts.Wants("received")) reader.Messages();
        if (facts.Wants("like") || facts.Wants("coin") || facts.Wants("favorite")) reader.Engagements();
    }

    private string? Name(string? id) => id == null ? null : users.GetValueOrDefault(id)?.Text("name");

    private void Add(SiteRow row, string kind, long at, string account, string? key, JsonObject data)
    {
        var item = key == null ? null : media.GetValueOrDefault(key);
        var title = item?.Text("title") ?? row.Text("title");
        data["account"] = account;
        data["media_key"] = key;
        data["title"] = title;
        data["url"] = key?.Split(':') switch
        {
            ["av", var aid] => "https://www.bilibili.com/video/" + (item?.Text("bvid") ?? "av" + aid),
            ["ep", var ep] => "https://www.bilibili.com/bangumi/play/ep" + ep,
            ["cv", var cv] => "https://www.bilibili.com/read/cv" + cv,
            _ => null
        };
        if (kind is not ("comment" or "received")) data["author"] = Name(item?.Text("author_id"));
        row.Add(kind, at, (string?)data["text"] ?? title ?? key ?? kind, data);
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

    private void Watches()
    {
        var parts = facts.Details("part", "page", "duration_ms");
        var history = facts.Rows("history_item", "business", "media_key", "cid", "page", "viewed_at", "progress_ms", "finished", "device_type");
        var days = new Dictionary<(string Key, DateOnly Date), (SiteRow Row, long At)>();
        foreach (var (row, at) in Revisions(history, "viewed_at"))
        {
            var key = (row.Key, facts.Range.DayAt(at).Date);
            if (!days.TryGetValue(key, out var old) || old.At < at || old.At == at && row.At < old.Row.At)
                days[key] = (row, at);
        }
        foreach (var (row, at) in days.Values)
        {
            if (!facts.Range.Contains(at)) continue;
            var key = row.Text("media_key");
            var part = row.Text("cid") is string cid ? parts.GetValueOrDefault(cid) : null;
            var duration = part?.Number("duration_ms") ?? (key == null ? null : media.GetValueOrDefault(key)?.Number("duration_ms"));
            Add(row, "watch", at, row.Key.Split('/')[0], key, new()
            {
                ["business"] = row.Text("business"), ["page"] = row.Number("page") ?? part?.Number("page"),
                ["duration_ms"] = duration, ["progress_ms"] = row.Number("progress_ms"), ["finished"] = row.Number("finished") == 1,
                ["client"] = row.Number("device_type") switch
                {
                    1 or 3 or 5 or 7 => "phone", 2 => "web", 4 or 6 => "pad", 33 => "tv", null => null, var n => $"unknown:{n}"
                }
            });
        }
    }

    private void Messages()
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
                Add(row, "comment", at, account, row.Text("media_key"), new()
                {
                    ["text"] = row.Text("text"), ["to"] = parent == null ? null : new JsonObject
                    {
                        ["author"] = Name(parent.Text("author_id")), ["text"] = parent.Text("text")
                    }
                });
            }
        }
        if (!facts.Wants("received")) return;
        foreach (var row in facts.Details("inbox_message", "happened_at", "media_key", "kind", "sender_id",
                     "source_text", "target_text", "target_id", "title").Values)
        {
            if (row.Number("happened_at") is not long at || !facts.Range.Contains(at)) continue;
            var reply = row.Text("kind") == "reply";
            var post = row.Text("target_text") ?? (row.Text("target_id") is string id ? comments.GetValueOrDefault(id)?.Text("text") : null);
            Add(row, "received", at, row.Key.Split('/')[0], row.Text("media_key"), new()
            {
                ["type"] = reply ? "reply" : "mention", ["text"] = row.Text("source_text"),
                ["from"] = Name(row.Text("sender_id")), ["post"] = reply ? post : null
            });
        }
    }

    private void Engagements()
    {
        var actions = facts.Rows("action", "account", "action", "media_key", "folder_id", "coins").ToArray();
        var engagements = facts.Rows("engagement", "liked", "coins", "coined_at").ToArray();
        if (facts.Wants("like"))
        foreach (var (row, account, kind, id, after) in facts.Reactions(actions, engagements))
        {
            var data = new JsonObject();
            if (after != null) data["after"] = facts.Range.Format(after.Value);
            Add(row, kind, row.At, account, id, data);
        }
        if (facts.Wants("coin"))
        {
            var records = new List<Record>();
            foreach (var (row, at) in Revisions(engagements, "coined_at"))
            {
                var key = row.Key.Split('/');
                records.Add(new(row, at, key[0], key[1], null, row.Number("coins")));
            }
            foreach (var item in WithActions(records, actions, "coin"))
                Add(item.Row, "coin", item.At, item.Account, item.Media, new() { ["coins"] = item.Coins });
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
                Add(item.Row, "favorite", item.At, item.Account, item.Media, new()
                {
                    ["folder"] = folders.GetValueOrDefault($"{item.Account}/{item.Folder}")?.Text("name")
                });
        }
    }

    private sealed record Record(SiteRow Row, long At, string Account, string Media, string? Folder, long? Coins);

    private static IEnumerable<Record> WithActions(List<Record> records, SiteRow[] actions, string kind)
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
                yield return item with { Row = action.Row, Coins = item.Coins ?? action.Coins };
            }
            else yield return item;
        }
        foreach (var action in pending.Values.SelectMany(list => list)) yield return action;
    }
}
