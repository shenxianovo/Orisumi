using System.Runtime.Versioning;
using System.Xml.Linq;
using Orisumi.Core;

namespace Orisumi.Desktop;

[SupportedOSPlatform("macos")]
internal static class AppStartup
{
    internal static async Task Install(Instance instance, SystemLocations locations, CancellationToken token, Launchd.StartupTiming? timing)
    {
        var label = instance.AppAgentLabel;
        var path = Path.Combine(locations.Agents, label + ".plist");
        var plist = Launchd.Plist(instance, new XElement("dict",
            new XElement("key", "Label"), new XElement("string", label),
            new XElement("key", "ProgramArguments"), new XElement("array",
                new XElement("string", HostBundle.AppExecutable(instance.Store.Host, instance.Name)), new XElement("string", "--menu-bar")),
            new XElement("key", "RunAtLoad"), new XElement("true"),
            // Start the GUI again after a crash, but not after Quit.
            new XElement("key", "KeepAlive"), new XElement("dict",
                new XElement("key", "SuccessfulExit"), new XElement("false"))));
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
        await Launchd.WaitUntilRunning(locations, label, token, timing);
    }
}
