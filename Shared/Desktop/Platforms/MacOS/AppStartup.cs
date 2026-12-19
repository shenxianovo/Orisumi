using System.Diagnostics;
using System.Runtime.Versioning;
using System.Xml.Linq;
using Orisumi.Core;

namespace Orisumi.Desktop;

[SupportedOSPlatform("macos")]
internal static class AppStartup
{
    internal static async Task Install(Instance instance, SystemLocations locations, CancellationToken token)
    {
        var label = instance.AppAgentLabel;
        var path = Path.Combine(locations.Agents, label + ".plist");
        var plist = Launchd.Plist(instance, new XElement("dict",
            new XElement("key", "Label"), new XElement("string", label),
            new XElement("key", "ProgramArguments"), new XElement("array",
                new XElement("string", HostBundle.AppExecutable(instance.Store.Host)), new XElement("string", "--menu-bar")),
            new XElement("key", "RunAtLoad"), new XElement("true")));
        // A job loaded at login is pinned to the signature the app had then, and macOS kills a replaced app started
        // from it, so kickstart is not enough: the job has to be registered again.
        await Launchd.StopAgent(path, locations, token);
        Directory.CreateDirectory(locations.Agents);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            plist.Save(temporary);
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            AtomicFile.Replace(temporary, path);
        }
        finally { File.Delete(temporary); }

        await Launchd.Bootstrap(locations, path, token);
        await WaitUntilRunning(locations, Launchd.Service(label), token);
    }

    // launchctl succeeds once the start is requested, even if macOS then refuses to run the program.
    private static async Task WaitUntilRunning(SystemLocations locations, string service, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var details = await Launchd.Print(locations, service, token) ?? "";
            if (Launchd.Field(details, "state") == "running") return;
            var exit = Launchd.LastExit(details);
            if (exit is not null || elapsed.Elapsed >= TimeSpan.FromSeconds(30))
                throw new IOException($"{service} 未能启动：{exit ?? "等待超时"}");
            await Task.Delay(100, token);
        }
    }
}
