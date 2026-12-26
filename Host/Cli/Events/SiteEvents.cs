using System.Text.Json.Nodes;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class SiteEvents
{
    internal static void Read(Dictionary<string, EventSink> devices, QueryRange range)
    {
        if (devices.Count == 0) return;
        var filter = devices.Values.First();
        var facts = devices.Values.Select(d => d.Facts).ToArray();
        if (filter.Emits("x"))
            foreach (var entry in SiteActivities.X(facts, range, filter.Wants))
                EmitX(devices[entry.Value.Device], entry);
        if (filter.Emits("bilibili"))
            foreach (var entry in SiteActivities.Bilibili(facts, range, filter.Wants))
                EmitBilibili(devices[entry.Value.Device], entry);
    }

    private static void EmitX(EventSink events, Event<XQuery.Activity> entry)
    {
        static JsonObject Who(XQuery.Person person) => XCommand.Who(person);
        var (at, a, stamp) = entry;
        var data = a.Latest is null ? new JsonObject() : XCommand.Counters(a.Latest, events.Range);
        data["account"] = a.Account;
        data["id"] = a.Id;
        data["url"] = a.Url;
        data["text"] = a.Text;
        if (a.ReplyUserId != null) data["in_reply_to_user_id"] = a.ReplyUserId;
        if (a.QuotedId != null) data["quoted_id"] = a.QuotedId;
        if (a.Mentions != null) data["mentions"] = JsonNode.Parse(a.Mentions);
        if (a.Media != null) data["media"] = JsonNode.Parse(a.Media);
        switch (a.Kind)
        {
            case "follow" or "unfollow":
                data["user"] = Who(a.Author);
                break;
            case "post":
                data["client"] = a.Client;
                data["type"] = a.Type;
                if (a.TargetAuthor is { } author)
                {
                    var to = Who(author);
                    to["id"] = a.TargetId;
                    to["text"] = a.TargetText;
                    data["to"] = to;
                }
                break;
            case "received":
                data["from"] = Who(a.Author);
                data["type"] = a.Type;
                data["post"] = a.TargetId == null ? null : new JsonObject { ["id"] = a.TargetId, ["text"] = a.TargetText };
                break;
            default:
                data["author"] = Who(a.Author);
                if (a.After is long after) data["after"] = events.Range.Format(after);
                break;
        }
        events.Add("x", a.Kind, at, a.Summary, stamp, data);
    }

    private static void EmitBilibili(EventSink events, Event<BilibiliQuery.Activity> entry)
    {
        var (at, a, stamp) = entry;
        var data = new JsonObject();
        switch (a.Kind)
        {
            case "watch":
                var watch = a.Watch!;
                data["business"] = watch.Business;
                data["page"] = watch.Page;
                data["duration_ms"] = watch.DurationMs;
                data["progress_ms"] = watch.ProgressMs;
                data["finished"] = watch.Finished;
                data["client"] = watch.Client;
                break;
            case "comment":
                data["text"] = a.Text;
                data["to"] = a.To == null ? null : new JsonObject { ["author"] = a.To.Author, ["text"] = a.To.Text };
                break;
            case "received":
                data["type"] = a.Type;
                data["text"] = a.Text;
                data["from"] = a.From;
                data["post"] = a.Post;
                break;
            case "coin": data["coins"] = a.Coins; break;
            case "favorite": data["folder"] = a.Folder; break;
            default: if (a.After is long after) data["after"] = events.Range.Format(after); break;
        }
        data["account"] = a.Account;
        data["media_key"] = a.MediaKey;
        data["title"] = a.Title;
        data["url"] = a.Url;
        if (a.Kind is not ("comment" or "received")) data["author"] = a.Author;
        events.Add("bilibili", a.Kind, at, a.Summary, stamp, data);
    }
}
