using Orisumi.Core;
using Orisumi.Desktop;

namespace Orisumi.Dev;

internal sealed class WindowsHostBuilder : IHostBuilder
{
    public CommandProcess Run => RunProcess.RunCommand;
    public async Task Complete(string checkout, string directory, string instance, string? version, string identity,
        CancellationToken token)
    {
        await ReleaseBuild.PublishAot(checkout, directory, "supervisor", Repository.SupervisorProject,
            version, identity, Platforms.CurrentRid, RunProcess.Dotnet, token);
        await ReleaseBuild.PublishAot(checkout, directory, "app", Repository.AppProject,
            version, identity, Platforms.CurrentRid, RunProcess.Dotnet, token);
        // WinUI brings a few hundred files of its own; they stay in a folder beside the host's.
        await ReleaseBuild.PublishAot(checkout, Path.Combine(directory, "window"), "window", Repository.WindowProject,
            version, identity, Platforms.CurrentRid, RunProcess.Dotnet, token);
        foreach (var file in new[] { WindowsInstallation.AppExecutable, "AppIcon.png", @"window\orisumi-window.exe", @"window\orisumi-window.pri",
                     @"window\App.xbf", @"window\AppIcon.png", @"window\Microsoft.UI.Xaml.dll" })
        {
            var path = Path.Combine(directory, file);
            if (!File.Exists(path)) throw new FileNotFoundException($"缺少托盘或窗口发布文件：{path}", path);
        }
    }
}
