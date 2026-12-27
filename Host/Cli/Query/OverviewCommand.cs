using System.CommandLine;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class OverviewCommand
{
    internal static Command Create(Option<string?> store, JsonOutput output)
    {
        var from = RangeOptions.FromOption();
        var to = RangeOptions.ToOption();
        var zone = RangeOptions.ZoneOption();
        var command = new Command("overview", "列出全库来源与时间范围，指定区间时按日输出设备与账号汇总的 JSON Lines。") { from, to, zone };
        command.SetAction(result =>
        {
            var location = new Store(result.GetValue(store) ?? Instance.DefaultRoot());
            var first = result.GetValue(from);
            var last = result.GetValue(to);
            var range = QueryRange.Parse(first, last, result.GetValue(zone));
            OverviewJson.Write(output, location, range, inventory: first == null && last == null);
        });
        return command;
    }
}
