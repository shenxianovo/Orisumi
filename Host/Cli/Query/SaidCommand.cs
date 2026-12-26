using System.CommandLine;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class SaidCommand
{
    internal static Command Create(Option<string?> store, JsonOutput output)
    {
        var from = RangeOptions.FromOption();
        var to = RangeOptions.ToOption();
        var zone = RangeOptions.ZoneOption();
        var sources = new Option<string[]>("--source") { Description = "只读指定来源，可重复。" };
        sources.AcceptOnlyFromAmong("claude", "codex", "antigravity", "chatgpt");
        var session = new Option<string?>("--session") { Description = "只读指定会话，子会话 ID 按根会话处理。" };
        var replies = new Option<bool>("--replies") { Description = "包含助手的可见回复。" };
        var agents = new Option<bool>("--agents") { Description = "包含派发的任务、自动化、子会话和 sidechain 里的输入。" };
        var around = new Option<string?>("--around") { Description = "按原始行定位上下文。只限制显式给出的时间边界，锚点须在范围内。" };
        var context = new Option<int>("--context") { Description = "定位消息前后各取的条数。", DefaultValueFactory = _ => 10 };
        var command = new Command("said", "按时间读取对话消息，输出 JSON Lines。")
            { from, to, zone, sources, session, replies, agents, around, context };
        command.SetAction(result =>
        {
            var value = result.GetValue(around);
            var count = result.GetValue(context);
            if (count < 0 || value == null && result.GetResult(context) is { Implicit: false })
                throw new ArgumentException("--context 需要 --around，且条数不能为负。");
            var range = QueryRange.Parse(result.GetValue(from), result.GetValue(to), result.GetValue(zone), defaultToToday: value == null);
            var location = new Store(result.GetValue(store) ?? Instance.DefaultRoot());
            var entries = SaidQuery.Read(location, range, result.GetValue(sources) ?? [], result.GetValue(session),
                result.GetValue(replies), result.GetValue(agents), value, count);
            if (entries == null)
            {
                Console.Error.WriteLine($"在查询范围内找不到对应的消息：{value}");
                return 1;
            }
            foreach (var entry in entries) entry.Write(output, range);
            return 0;
        });
        return command;
    }
}
