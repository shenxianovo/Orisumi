using System.CommandLine;
using Orisumi.Core;

namespace Orisumi.Cli.Capture;

internal static class CaptureCommand
{
    internal static Command Create(Option<string?> store, DesktopServices? desktop, TextWriter output, string? baseDirectory)
    {
        var from = new Option<string>("--from") { Required = true, Description = "起始日期或带时区偏移的 ISO 8601 时刻（含）。" };
        var to = new Option<string>("--to") { Required = true, Description = "结束日期（含）或带时区偏移的 ISO 8601 时刻（不含）。" };
        var zone = RangeOptions.ZoneOption();
        var thisHost = new Option<bool>("--this-host") { Description = "只读本机来源库。" };
        var coverage = new Command("coverage", "查询各来源的观测、失败与中断证据。") { from, to, zone, thisHost };
        coverage.SetAction(result =>
        {
            var location = result.GetValue(store) ?? Instance.DefaultRoot();
            var local = new Store(location);
            var names = Platforms.Collectors(Platforms.CurrentRid);
            CaptureCoverage.Write(location, result.GetRequiredValue(from), result.GetRequiredValue(to), result.GetValue(zone),
                names.Where(local.CollectorEnabled), output, result.GetValue(thisHost));
        });
        var capture = new Command("capture", "管理本机采集器。");
        if (desktop is not null) AddManagement(capture, store, desktop, output, baseDirectory);
        capture.Add(coverage);
        var json = new Option<bool>("--json") { Description = "以 JSON 输出采集漂移。" };
        var all = new Option<bool>("--all") { Description = "包含已声明和仅旧版报告的项。" };
        var drift = new Command("drift", "查看来源结构变化和近期停止出现的事实。") { json, all, thisHost };
        drift.SetAction(result => CaptureDrift.Write(new Store(result.GetValue(store) ?? Instance.DefaultRoot()),
            result.GetValue(thisHost), result.GetValue(all), result.GetValue(json), output));
        capture.Add(drift);
        return capture;
    }

    private static void AddManagement(Command capture, Option<string?> store, DesktopServices desktop, TextWriter output, string? baseDirectory)
    {
        var start = new Command("start", "启动或重启本机采集器，保留已采集的数据。");
        start.SetAction((result, token) =>
        {
            var instance = Instance.Open(result.GetValue(store) ?? Instance.DefaultRoot());
            return CaptureStartup.Start(instance, desktop.Jobs(instance), output, token, baseDirectory);
        });
        var stop = new Command("stop", "停止这个实例的采集。");
        stop.SetAction((result, token) =>
        {
            var instance = Instance.Open(result.GetValue(store) ?? Instance.DefaultRoot());
            return CaptureStartup.Stop(instance, desktop.Jobs(instance), output, token);
        });
        var json = new Option<bool>("--json") { Description = "以 JSON 输出采集状态。" };
        var status = new Command("status", "查看本机采集器的进程与最近运行。") { json };
        status.SetAction((result, token) =>
        {
            var instance = result.GetValue(store) is { } location ? Instance.Open(location)
                : Instance.Resolve(baseDirectory ?? AppContext.BaseDirectory);
            return CaptureStatus.Write(instance, desktop.Jobs(instance), result.GetValue(json), output, token);
        });
        var today = new Command("today", "以 JSON 输出本机今天的采集时段、通道和问题，供托盘、菜单栏和窗口显示。");
        today.SetAction((result, token) =>
        {
            var instance = result.GetValue(store) is { } location ? Instance.Open(location)
                : Instance.Resolve(baseDirectory ?? AppContext.BaseDirectory);
            return CaptureToday.Write(instance, desktop.Jobs(instance), output, token);
        });
        capture.Add(start);
        capture.Add(stop);
        capture.Add(status);
        capture.Add(today);
    }
}
