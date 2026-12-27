using System.CommandLine;
using Orisumi.Core;

namespace Orisumi.Cli.Capture;

internal static class CaptureCommand
{
    internal static Command Create(Option<string?> store, DesktopServices? desktop, TextWriter output, string? baseDirectory)
    {
        var from = TimestampOption("--from", "查询起点（含），必须带 Z 或 UTC 偏移。");
        var to = TimestampOption("--to", "查询终点（不含），必须带 Z 或 UTC 偏移。");
        var thisHost = new Option<bool>("--this-host") { Description = "只读本机来源库。" };
        var coverage = new Command("coverage", "查询各来源的观测、失败与中断证据。") { from, to, thisHost };
        coverage.SetAction(async (result, token) =>
        {
            var location = result.GetValue(store) ?? Instance.DefaultRoot();
            var local = new Store(location);
            var manifest = ReleaseManifest.ReadInstalled(local);
            var names = manifest is null ? (await CollectorPrograms.Read(location, token, baseDirectory)).Select(p => p.Description.Name)
                : manifest.Components.Keys.Where(name => name != "host" && Platforms.Runs(name, Platforms.CurrentRid));
            CaptureCoverage.Write(location, result.GetValue(from), result.GetValue(to),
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

    private static Option<DateTimeOffset> TimestampOption(string name, string description) => new(name)
    {
        Description = description,
        Required = true,
        CustomParser = result =>
        {
            var value = result.Tokens.Single().Value;
            if (Timestamp.TryParse(value, out var timestamp))
                return timestamp;
            result.AddError($"{name} 必须是带 Z 或 UTC 偏移的 ISO 8601 时间。");
            return default;
        },
    };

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
            return CaptureStatus.Write(instance, desktop.Jobs(instance), result.GetValue(json), output, token, baseDirectory);
        });
        var today = new Command("today", "以 JSON 输出本机今天的采集时段、通道和问题，供托盘、菜单栏和窗口显示。");
        today.SetAction((result, token) =>
        {
            var instance = result.GetValue(store) is { } location ? Instance.Open(location)
                : Instance.Resolve(baseDirectory ?? AppContext.BaseDirectory);
            return CaptureToday.Write(instance, desktop.Jobs(instance), output, token, baseDirectory);
        });
        capture.Add(start);
        capture.Add(stop);
        capture.Add(status);
        capture.Add(today);
    }
}
