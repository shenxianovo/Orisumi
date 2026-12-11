using System.CommandLine;
using Orisumi.Cli.Day;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Cli;

internal static class SaidCommand
{
    private sealed record Line(SaidMessage Message, string Device, string Root, AgentMetadata.Session Info,
        string? Via, bool Visible);

    internal static Command Create(Option<string?> store, TextWriter output)
    {
        var from = new Option<string?>("--from") { Description = "起始本地日期（YYYY-MM-DD），默认今天。" };
        var to = new Option<string?>("--to") { Description = "结束本地日期（含），默认今天。" };
        var zone = new Option<string?>("--time-zone") { Description = "查询所用的 IANA 时区，默认本机时区。" };
        var sources = new Option<string[]>("--source") { Description = "只读指定来源，可重复。" };
        sources.AcceptOnlyFromAmong("claude", "codex", "antigravity");
        var session = new Option<string?>("--session") { Description = "只读指定会话，子会话 ID 按根会话处理。" };
        var replies = new Option<bool>("--replies") { Description = "包含助手的可见回复。" };
        var agents = new Option<bool>("--agents") { Description = "包含派发的任务、自动化、子会话和 sidechain 里的输入。" };
        var around = new Option<string?>("--around") { Description = "按原始行定位上下文，忽略日期范围。" };
        var context = new Option<int>("--context") { Description = "定位消息前后各取的条数。", DefaultValueFactory = _ => 10 };
        var command = new Command("said", "按时间读取对话消息，输出 JSON Lines。")
            { from, to, zone, sources, session, replies, agents, around, context };
        command.SetAction(result =>
        {
            var value = result.GetValue(around);
            var count = result.GetValue(context);
            if (count < 0 || value == null && result.GetResult(context) is { Implicit: false })
                throw new ArgumentException("--context 需要 --around，且条数不能为负。");
            var anchor = value == null ? null : FactRef.Parse(value);
            var range = value == null ? DayRange.Create(result.GetValue(from), result.GetValue(to), result.GetValue(zone)) :
                DayRange.Create(null, result.GetValue(zone)) with { From = long.MinValue, To = long.MaxValue };
            var location = new Store(result.GetValue(store) ?? Instance.DefaultRoot());
            var lines = Read(location, range, result.GetValue(sources) ?? [], result.GetValue(session),
                result.GetValue(replies), result.GetValue(agents), anchor)
                .OrderBy(line => line.Message.At).ThenBy(line => line.Device, StringComparer.Ordinal)
                .ThenBy(line => line.Message.Ref.ToString(), StringComparer.Ordinal);
            IEnumerable<Line> selected = lines;
            if (value != null)
            {
                var rows = anchor == null ? [] : lines.ToArray();
                var index = Array.FindIndex(rows, line => line.Message.Anchor);
                if (index < 0)
                {
                    Console.Error.WriteLine($"找不到对应的消息：{value}");
                    return 1;
                }
                selected = rows[Math.Max(0, index - count)..(int)Math.Min(rows.Length, (long)index + count + 1)];
            }
            foreach (var line in selected.Where(line => line.Visible || line.Message.Anchor))
                JsonLine.Write(output, json =>
                {
                    var message = line.Message;
                    json.WriteString("at", range.Format(message.At));
                    json.WriteString("device", line.Device);
                    json.WriteString("source", message.Ref.Source);
                    json.WriteString("session", line.Root);
                    json.WriteString("title", line.Info.Title);
                    json.WriteString("cwd", line.Info.Cwd);
                    json.WriteString("role", message.Reply ? "assistant" : "user");
                    json.WriteString("via", message.Reply ? null : line.Via);
                    json.WriteString("text", message.Text);
                    json.WriteString("ref", message.Ref.ToString());
                });
            return 0;
        });
        return command;
    }

    private static IEnumerable<Line> Read(Store store, DayRange range, string[] sources, string? session, bool replies, bool agents, FactRef? anchor)
    {
        foreach (var device in FactDevice.Read(store))
        foreach (var (source, streams) in device.Sources)
        {
            if (source is not ("claude" or "codex" or "antigravity") || sources.Length > 0 && !sources.Contains(source)) continue;
            string? anchorSession = null;
            if (anchor != null)
            {
                if (source != anchor.Source || streams.FirstOrDefault(s => s.Id == anchor.Stream)?.SegmentFor(anchor.Seq) is not { } path) continue;
                using var db = SegmentDb.Open(path);
                using var cmd = db.CreateCommand();
                var sql = source switch
                {
                    "claude" => "SELECT session FROM event WHERE seq=$p0",
                    "codex" => "SELECT thread FROM item WHERE seq=$p0",
                    _ => "SELECT coalesce(conversation,substr(key,1,instr(key,'/')-1)) FROM step WHERE seq=$p0"
                };
                anchorSession = cmd.Scalar(sql, anchor.Seq) as string;
                if (anchorSession == null) continue;
            }
            var metadata = new AgentMetadata();
            metadata.Read(source, streams.Select(s => s.Paths));
            var filter = session == null ? null : metadata.Root(session);
            if (anchorSession != null)
            {
                var root = metadata.Root(anchorSession);
                if (filter != null && filter != root) continue;
                filter = root;
            }
            var family = filter == null ? null : metadata.Family(filter);
            foreach (var message in SaidMessages.Read(source, streams, metadata, range, replies || anchor != null, agents || anchor != null, anchor, family))
            {
                var root = metadata.Root(message.Session);
                // Codex marks some threads (e.g. the guardian reviewer) as subagents without recording a parent.
                var agent = message.Sidechain ? "sidechain" : message.Automation ? "automation" :
                    root != message.Session || message.Via?.StartsWith("{\"subagent\"", StringComparison.Ordinal) == true ? "subagent" :
                    source == "codex" && message.Via == "exec" ? "exec" : null;
                var via = agent == null ? message.Via : "agent:" + agent;
                var visible = (replies || !message.Reply) && (agents || agent == null);
                if (visible || message.Anchor)
                    yield return new(message, device.Name ?? device.Key, root, metadata.Get(root), via, visible);
            }
        }
    }
}
