using System.CommandLine;
using Orisumi.Core;

namespace Orisumi.Cli.Day;

internal static class DayCommand
{
    internal static Command Create(Option<string?> store, TextWriter output)
    {
        var date = new Option<string?>("--date") { Description = "查询日期（YYYY-MM-DD），默认今天。" };
        var zone = QueryRange.ZoneOption();
        var command = new Command("day", "按设备汇总一天的活动，输出 JSON。") { date, zone };
        command.SetAction(result =>
        {
            var day = DayRange.Create(result.GetValue(date), result.GetValue(zone));
            var location = new Store(result.GetValue(store) ?? Instance.DefaultRoot());
            DayJson.Write(output, day, SourceReaders.Read(location, day)
                .OrderByDescending(device => device.ThisHost).ThenBy(device => device.Key, StringComparer.Ordinal));
        });
        return command;
    }
}
