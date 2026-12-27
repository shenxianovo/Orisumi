using System.Text.Json.Nodes;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class SiteEvents
{
    internal static void Read(FactDevice[] facts, Dictionary<string, EventSink> devices, EventSink shared)
    {
        EventSink Sink(string? device) => device == null ? shared : devices[device];
        if (shared.Emits("x"))
            foreach (var entry in SiteActivities.X(facts, shared.Range, shared.Wants))
                EmitX(Sink(entry.Value.Device), entry);
        if (shared.Emits("bilibili"))
            foreach (var entry in SiteActivities.Bilibili(facts, shared.Range, shared.Wants))
                EmitBilibili(Sink(entry.Value.Device), entry);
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
        if (a.After is long after) data["after"] = events.Range.Format(after);
        switch (a.Kind)
        {
            case "follow" or "unfollow":
                data["user"] = Who(a.Author);
                break;
            case "post":
                data["client"] = a.Client;
                if (a.ActionRef != null) data["action_ref"] = a.ActionRef.ToString();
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
            case "follow" or "unfollow": data["target"] = a.Target; break;
        }
        data["account"] = a.Account;
        if (a.After is long after) data["after"] = events.Range.Format(after);
        data["media_key"] = a.MediaKey;
        data["title"] = a.Title;
        data["url"] = a.Url;
        if (a.Kind is not ("comment" or "received")) data["author"] = a.Author;
        events.Add("bilibili", a.Kind, at, a.Summary, stamp, data);
    }
}
