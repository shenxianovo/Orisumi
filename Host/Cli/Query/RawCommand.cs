using System.CommandLine;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class RawCommand
{
    internal static Command Create(Option<string?> store, JsonOutput output) =>
        new("raw", "按分段的自描述读取原始表，不解读来源。")
        {
            Tables(store, output), Values(store, output), Rows(store, output), State(store, output)
        };

    private static Store Location(ParseResult result, Option<string?> store) => new(result.GetValue(store) ?? Instance.DefaultRoot());
    private static Argument<string> TableArgument() => new("table") { Description = "<来源>.<表>，例如 macos.window。" };
    private static Option<string[]> WhereOption() => new("--where")
        { Description = "条件可重复，同时成立。字段=值、字段~子串、字段:value|null|unknown|cleared、字段:A..B、字段:length:A..B。" +
            "范围可省一端。数值、文本长度（UTF-16）和 BLOB 字节数含两端。utc_ms 同 --from、--to，含结束日期，不含结束时刻。" };

    private static Option<string?> DeviceOption() => new("--device") { Description = "只读一台设备，用设备键，默认全部。" };

    private static Command Tables(Option<string?> store, JsonOutput output)
    {
        var command = new Command("tables", "列出每张表的声明，以及各分段里每个字段的填写数，输出 JSON Lines。");
        command.SetAction(result =>
        {
            RawQuery.Tables(output, Location(result, store));
        });
        return command;
    }

    private static Command Values(Option<string?> store, JsonOutput output)
    {
        var (table, device, where, from, to, zone) = (TableArgument(), DeviceOption(), WhereOption(), RangeOptions.FromOption(), RangeOptions.ToOption(), RangeOptions.ZoneOption());
        var only = new Option<string[]>("--field") { Description = "只统计指定字段，可重复，默认全部。" };
        var limit = new Option<int>("--limit") { Description = "每个字段最多列出几个值。", DefaultValueFactory = _ => 20 };
        (from.Description, to.Description) = ("按观测时间截取，默认不限。", "按观测时间截取，默认不限。");
        var command = new Command("values", "统计一张表每个字段的取值与分布，输出 JSON Lines。") { table, device, only, where, from, to, zone, limit };
        command.SetAction(result =>
        {
            var range = QueryRange.Parse(result.GetValue(from), result.GetValue(to), result.GetValue(zone), defaultToToday: false);
            RawQuery.Values(output, Location(result, store), result.GetRequiredValue(table), range,
                result.GetValue(device), result.GetValue(where) ?? [], result.GetValue(only) ?? [], result.GetValue(limit));
        });
        return command;
    }

    private static Command Rows(Option<string?> store, JsonOutput output)
    {
        var (table, device, where, from, to, zone) = (TableArgument(), DeviceOption(), WhereOption(), RangeOptions.FromOption(), RangeOptions.ToOption(), RangeOptions.ZoneOption());
        var limit = new Option<int>("--limit") { Description = "最多列出几行。", DefaultValueFactory = _ => 100 };
        var after = new Option<string?>("--after") { Description = "从上一页最后一行的 cursor 之后继续。" };
        (from.Description, to.Description) = ("按观测时间截取，默认不限。", "按观测时间截取，默认不限。");
        var command = new Command("rows", "按观测时间从新到旧列出原始行，输出 JSON Lines。") { table, device, where, from, to, zone, limit, after };
        command.SetAction(result =>
        {
            var range = QueryRange.Parse(result.GetValue(from), result.GetValue(to), result.GetValue(zone), defaultToToday: false);
            RawQuery.Rows(output, Location(result, store), result.GetRequiredValue(table), range,
                result.GetValue(device), result.GetValue(where) ?? [], result.GetValue(limit), result.GetValue(after));
        });
        return command;
    }

    private static Command State(Option<string?> store, JsonOutput output)
    {
        var (table, device, from, to, zone) = (TableArgument(), DeviceOption(), RangeOptions.FromOption(), RangeOptions.ToOption(), RangeOptions.ZoneOption());
        var key = new Option<string?>("--key") { Description = "只读一个对象，保留完整历史。" };
        var limit = new Option<int>("--limit") { Description = "未指定 --key 时，抽样表最多列出几个对象，最近观测优先。", DefaultValueFactory = _ => RawQuery.DefaultSampleLimit };
        var command = new Command("state", "按流还原字段的连续区间或抽样观测与最后已知值，输出 JSON Lines。") { table, device, key, from, to, zone, limit };
        command.SetAction(result =>
        {
            var range = QueryRange.Parse(result.GetValue(from), result.GetValue(to), result.GetValue(zone));
            RawQuery.State(output, Location(result, store), result.GetRequiredValue(table), range,
                result.GetValue(device), result.GetValue(key), result.GetValue(limit));
        });
        return command;
    }
}
