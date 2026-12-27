using System.CommandLine;
using Orisumi.Capture.Hosting;
using Orisumi.Collectors.Antigravity;
using Orisumi.Collectors.Browser;
using Orisumi.Collectors.Claude;
using Orisumi.Collectors.Codex;
using Orisumi.Collectors.Sync;
using Orisumi.Core;

namespace Orisumi.Cli;

internal static partial class Commands
{
    private static partial void AddPlatformCollectors(RootCommand root, Option<string?> store);

    private static void AddCollectors(RootCommand root, Option<string?> store, TextWriter output)
    {
        root.Add(Watch("antigravity", "持续监听 Antigravity 会话并增量导入。", store, AntigravityCollector.Watch));
        root.Add(Watch("browser", "常驻接收浏览器扩展的 WebSocket 消息。", store,
            (path, stop) => BrowserServer.Run(Instance.Open(path), stop)));
        root.Add(Watch("claude", "持续监听 Claude Code 会话日志并增量导入。", store, ClaudeCollector.Watch));
        root.Add(Watch("codex", "持续监听 Codex 会话并增量导入。", store, CodexCollector.Watch));

        var sync = Watch("sync", "持续监听并按计划同步观测库。", store,
            (path, stop) => SyncService.Watch(Instance.Open(path), stop));
        var peer = new Option<string?>("--peer");
        var wait = new Option<bool>("--wait") { Description = "每个对端同步会话忙时，最多等待 90 秒再试。" };
        var now = new Command("now", "立即与对端同步。") { peer, wait };
        now.SetAction((result, token) => SyncService.Now(Instance.Open(result.GetValue(store) ?? Instance.DefaultRoot()),
            result.GetValue(peer), output, token, result.GetValue(wait)));
        sync.Add(now);
        root.Add(sync);
        AddPlatformCollectors(root, store);
    }

    private static Command Watch(string source, string description, Option<string?> store,
        Func<string, CancellationToken, Task> watch)
    {
        var capture = new Command("capture", description);
        capture.SetAction((result, token) => CaptureLifetime.Run(
            stop => watch(result.GetValue(store) ?? Instance.DefaultRoot(), stop), token));
        return new Command(source, description) { capture };
    }

    private static Command Foreground(string source, string description, Option<string?> store,
        Func<string, int?, int?, CancellationToken, Task<int>> run)
    {
        var seconds = new Argument<int?>("seconds")
        {
            Description = "采集秒数，省略时持续运行。",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var threshold = new Option<int?>("--afk-threshold") { Description = "进入离开状态前的无输入秒数。" };
        var capture = new Command("capture", description) { seconds, threshold };
        capture.SetAction((result, token) =>
        {
            var duration = result.GetValue(seconds);
            var idle = result.GetValue(threshold);
            if (duration is <= 0 || idle is <= 0)
                throw new ArgumentException("seconds 和 --afk-threshold 必须是正整数。");
            return run(result.GetValue(store) ?? Instance.DefaultRoot(), duration, idle, token);
        });
        return new Command(source, description) { capture };
    }
}
