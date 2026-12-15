using System.CommandLine;
using Orisumi.Core;

namespace Orisumi.Cli;

internal static class EventsCommand
{
    internal static Command Create(Option<string?> store, TextWriter output)
    {
        var from = QueryRange.FromOption();
        var to = QueryRange.ToOption();
        var zone = QueryRange.ZoneOption();
        var sources = new Option<string[]>("--source") { Arity = ArgumentArity.OneOrMore, Description = "只读指定来源，可重复。" };
        var kinds = new Option<string[]>("--kind") { Arity = ArgumentArity.OneOrMore, Description = "只列指定类型，可重复。按键和点击需明确指定。" };
        var match = new Option<string?>("--match") { Description = "在摘要、明细字符串、消息全文和工具调用参数中查找子串，忽略大小写。" };
        var command = new Command("events", "跨设备、来源按时间列出活动，输出 JSON Lines。")
            { from, to, zone, sources, kinds, match };
        command.SetAction(result =>
        {
            var range = QueryRange.Parse(result.GetValue(from), result.GetValue(to), result.GetValue(zone));
            var location = new Store(result.GetValue(store) ?? Instance.DefaultRoot());
            var entries = SourceReaders.Events(location, range, result.GetValue(sources) ?? [],
                result.GetValue(kinds) ?? [], result.GetValue(match));
            foreach (var entry in entries.OrderBy(e => e.At).ThenBy(e => e.Device, StringComparer.Ordinal)
                .ThenBy(e => e.Source, StringComparer.Ordinal).ThenBy(e => e.Ref, StringComparer.Ordinal))
                entry.Write(output, range);
        });
        return command;
    }
}
