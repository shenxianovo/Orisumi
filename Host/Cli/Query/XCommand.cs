using System.CommandLine;
using System.Text.Json.Nodes;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class XCommand
{
    internal static Command Create(Option<string?> store, JsonOutput output)
    {
        var command = new Command("x", "查询 X 最近已知的关系和统计，输出 JSON Lines。读取时间不代表操作时间。");
        foreach (var (list, description) in new[] {
            ("reactions", "谁给本人帖子点赞、转帖，不含本人。"), ("followers", "已知粉丝。"),
            ("following", "本人关注的用户。"), ("likes", "本人点过赞、未见取消的帖子。"),
            ("bookmarks", "本人的书签，含时间不明的书签。"), ("metrics", "每条本人帖子的最新指标。"),
            ("account", "本人账号统计。") })
        {
            var account = new Option<string?>("--account") { Description = "本人的账号 ID。" };
            var post = new Option<string?>("--post") { Description = "帖子 ID。" };
            var author = list is "likes" or "bookmarks" or "metrics";
            var user = author
                ? new Option<string?>("--author") { Description = "帖子作者的用户 ID 或 @用户名。" }
                : new Option<string?>("--user") { Description = "对方的用户 ID 或 @用户名。" };
            var zone = RangeOptions.ZoneOption();
            var sub = new Command(list, description) { account, zone };
            if (list is "reactions" or "likes" or "bookmarks" or "metrics") sub.Add(post);
            if (list is not ("metrics" or "account")) sub.Add(user);
            sub.SetAction(result =>
            {
                var location = new Store(result.GetValue(store) ?? Instance.DefaultRoot());
                var range = new QueryRange(QueryRange.ResolveZone(result.GetValue(zone)), long.MinValue, long.MaxValue);
                var owner = result.GetValue(account);
                var pid = sub.Options.Contains(post) ? result.GetValue(post) : null;
                var actor = sub.Options.Contains(user) ? result.GetValue(user) : null;
                var devices = FactDevice.Read(location, ["x"]).ToArray();
                var byStream = FactDevice.ByStream(devices);
                var names = devices.ToDictionary(d => d.Key, d => d.Name);
                foreach (var item in XQuery.Snapshots(devices, list))
                {
                    if (owner != null && owner != item.Account || pid != null && pid != item.PostId ||
                        actor != null && actor != item.User?.UserId &&
                        !actor.TrimStart('@').Equals(item.User?.Handle, StringComparison.OrdinalIgnoreCase)) continue;
                    output.WriteObject(json =>
                    {
                        json.WriteString("account", item.Account);
                        json.WriteString("kind", item.Kind);
                        json.WriteString("device", item.Device);
                        json.WriteString("device_name", item.Device == null ? null : names[item.Device]);
                        json.WriteString("ref", item.Stamp.Ref.ToString());
                        json.WriteString("read_at", range.Format(item.ReadAt));
                        if (item.ConfirmedAt is long confirmed) json.WriteString("confirmed_at", range.Format(confirmed));
                        Observer.Write(json, item.Stamp, byStream);
                        if (item.PostId != null)
                        {
                            json.WriteString("post_id", item.PostId);
                            json.WriteString("url", $"https://x.com/i/status/{item.PostId}");
                            json.WriteString("text", item.Text);
                        }
                        if (item.User != null)
                        {
                            json.WritePropertyName(author ? "author" : "user");
                            Who(item.User).WriteTo(json);
                        }
                        if (item.Counts != null)
                            foreach (var p in Counters(item.Counts, range))
                            {
                                json.WritePropertyName(p.Key);
                                p.Value!.WriteTo(json);
                            }
                    });
                }
            });
            command.Add(sub);
        }
        return command;
    }

    internal static JsonObject Who(XQuery.Person person) => new()
    {
        ["user_id"] = person.UserId, ["name"] = person.Name, ["handle"] = person.Handle, ["avatar_url"] = person.AvatarUrl
    };

    internal static JsonObject Counters(XQuery.Metrics metrics, QueryRange range)
    {
        var counts = new JsonObject();
        var times = new JsonObject();
        var confirmations = new JsonObject();
        foreach (var (field, metric) in metrics.Values)
        {
            var name = field.EndsWith("_json", StringComparison.Ordinal) ? field[..^5] : field;
            counts[name] = metric.Value is long count ? JsonValue.Create(count) : JsonNode.Parse((string)metric.Value);
            times[name] = range.Format(metric.ReadAt);
            if (metric.ConfirmedAt is long confirmed) confirmations[name] = range.Format(confirmed);
        }
        var result = new JsonObject { ["metrics"] = counts, ["metrics_read_at"] = times };
        if (confirmations.Count != 0) result["metrics_confirmed_at"] = confirmations;
        return result;
    }
}
