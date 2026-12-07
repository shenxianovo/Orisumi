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
        var devices = new Dictionary<string, DayDevice>(StringComparer.Ordinal);
        foreach (var source in store.FactSources())
        {
            var metadata = new List<(DayDevice Device, string[] Paths)>();
            var browserStreams = new List<(DayDevice Device, string[] Paths)>();
            foreach (var stream in FactStream.Read(store, source))
            {
                var key = stream.Host.DeviceKey(stream.Id);
                if (!devices.TryGetValue(key, out var device))
                    devices.Add(key, device = new(key, stream.Host.IsThisHost(host), stream.Host.Platform ?? source));
                device.Databases.Add(new(source, stream.Id, stream.Missing));
                foreach (var r in SegmentRows.Read(stream.Paths, "SELECT started_at,host_json FROM _runs WHERE host_json IS NOT NULL"))
                    if (SegmentFolder.ObservedHostName(r.Text(1), r.GetInt64(0)) is { } observation && observation.At > device.NameAt)
                        (device.NameAt, device.Name) = observation;

                switch (source)
                {
                    case "macos" or "windows": DaySystem.ReadInto(stream.Paths, day, titles, source, device); break;
                    case "browser": browserStreams.Add((device, stream.Paths)); break;
                    case "claude" or "codex" or "antigravity":
                        var eventPaths = source == "antigravity"
                            ? stream.Paths
                            : SegmentFolder.SelectSegments(stream.Paths, day.From, day.To);
                        device.Agents.ReadEvents(source, eventPaths, day);
                        metadata.Add((device, stream.Paths));
                        break;
                }
            }
            foreach (var group in browserStreams.GroupBy(item => item.Device))
                DayBrowser.ReadInto(group.Select(item => item.Paths), day, titles, group.Key);
            foreach (var group in metadata.GroupBy(item => item.Device))
                group.Key.Agents.ReadMetadata(source, group.Select(item => item.Paths));
        }
        return devices.Values.OrderByDescending(device => device.ThisHost).ThenBy(device => device.Key, StringComparer.Ordinal);
    }
}
