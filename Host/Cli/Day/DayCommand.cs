using System.CommandLine;
using Orisumi.Core;
using Orisumi.Capture.Segments;

namespace Orisumi.Cli.Day;

internal static class DayCommand
{
    internal static Command Create(Option<string?> store, TextWriter output)
    {
        var date = new Option<string?>("--date") { Description = "查询日期（YYYY-MM-DD），默认今天。" };
        var zone = new Option<string?>("--time-zone") { Description = "查询所用的 IANA 时区，默认本机时区。" };
        var command = new Command("day", "按设备汇总一天的活动，输出 JSON。") { date, zone };
        command.SetAction(result =>
        {
            var day = DayRange.Create(result.GetValue(date), result.GetValue(zone));
            var location = new Store(result.GetValue(store) ?? Instance.DefaultRoot());
            var titles = DayTitles.Read(location);
            DayJson.Write(output, day, ReadDevices(location, day, titles, HostIdentity.Read()));
        });
        return command;
    }

    private static IEnumerable<DayDevice> ReadDevices(Store store, DayRange day, DayTitles titles, HostIdentity host)
    {
        var devices = new List<DayDevice>();
        foreach (var facts in FactDevice.Read(store))
        {
            var device = new DayDevice(facts.Key, facts.Host.IsThisHost(host), facts.Platform) { Name = facts.Name };
            devices.Add(device);
            foreach (var (source, streams) in facts.Sources)
            {
                foreach (var stream in streams)
                {
                    device.Databases.Add(new(source, stream.Id, stream.Missing));
                    if (source is "macos" or "windows") DaySystem.ReadInto(stream.Paths, day, titles, source, device);
                    if (source is "claude" or "codex" or "antigravity")
                    {
                        var paths = source == "antigravity" ? stream.Paths : SegmentFolder.SelectSegments(stream.Paths, day.From, day.To);
                        device.Agents.ReadEvents(source, paths, day);
                    }
                }
                if (source == "browser") DayBrowser.ReadInto(streams.Select(s => s.Paths), day, titles, device);
                if (source is "claude" or "codex" or "antigravity") device.Agents.ReadMetadata(source, streams.Select(s => s.Paths));
            }
        }
        return devices.OrderByDescending(device => device.ThisHost).ThenBy(device => device.Key, StringComparer.Ordinal);
    }
}
