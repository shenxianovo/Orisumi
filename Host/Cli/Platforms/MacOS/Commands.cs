using System.CommandLine;
using Orisumi.Collectors.MacOS;
using Orisumi.Collectors.Xiaomi;
using Orisumi.Desktop;
using Orisumi.Core;

namespace Orisumi.Cli;

internal static partial class Commands
{
    private static partial DesktopServices? CurrentDesktop() => new(
        instance => new MacCollectorJobs(instance, SystemLocations.Current),
        instance => new MacInstallation(instance, SystemLocations.Current, HostBundle.Tools.Current));

    private static partial void AddPlatformCollectors(RootCommand root, Option<string?> store)
    {
        root.Add(Foreground("macos", "监听 macOS 前台活动。", store,
            (path, seconds, threshold, _) => MacOSForeground.Run(path, seconds,
                captureWindows: true, threshold, captureInput: true, captureMicrophone: true,
                captureAudioOutput: true, captureCamera: true)));

        var xiaomi = Watch("xiaomi", "从小米运动健康云补读并持续采集。", store,
            (path, stop) => XiaomiCollector.Watch(new Store(path), stop));
        var login = new Command("login", "扫码登录小米账号，在本机钥匙串保存运动健康会话并启用采集。");
        login.SetAction((result, token) => Login.Run(Instance.Open(result.GetValue(store) ?? Instance.DefaultRoot()), token));
        xiaomi.Add(login);
        root.Add(xiaomi);
    }
}
