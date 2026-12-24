using System.CommandLine;
using Orisumi.Core;
using Orisumi.Query;
using Orisumi.Query.Day;

namespace Orisumi.Cli;

internal static class DayCommand
{
    internal static Command Create(Option<string?> store, JsonOutput output)
    {
        var date = new Option<string?>("--date") { Description = "查询日期（YYYY-MM-DD），默认今天。" };
        var zone = RangeOptions.ZoneOption();
        var command = new Command("day", "按设备汇总一天的活动，输出 JSON。") { date, zone };
        command.SetAction(result =>
        {
            var day = DayRange.Create(result.GetValue(date), result.GetValue(zone));
            var location = new Store(result.GetValue(store) ?? Instance.DefaultRoot());
            DayJson.Write(output, location, day);
        });
        return command;
    }
}
