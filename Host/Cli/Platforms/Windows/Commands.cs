using System.CommandLine;
using Orisumi.Collectors.Valorant;
using Orisumi.Collectors.VRChat;
using Orisumi.Collectors.Windows;
using Orisumi.Desktop;

namespace Orisumi.Cli;

internal static partial class Commands
{
    private static partial DesktopServices? CurrentDesktop() => new(
        instance => new WindowsCollectorJobs(instance), instance => new WindowsInstallation(instance));

    private static partial void AddPlatformCollectors(RootCommand root, Option<string?> store)
    {
        root.Add(Watch("valorant", "轮询无畏契约国服和 VALORANT 国际服的游戏日志。", store, ValorantCollector.Watch));
        root.Add(Watch("vrchat", "持续轮询 VRChat 输出日志并增量导入。", store, VRChatCollector.Watch));
        root.Add(Foreground("windows", "监听 Windows 前台活动。", store,
            (path, seconds, threshold, token) => WindowsForeground.Run(path, seconds,
                windows: true, input: true, threshold ?? 300, new(true, true, true), token)));
    }
}
