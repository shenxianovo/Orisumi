using System.Runtime.InteropServices;
using Orisumi.Desktop;
using Orisumi.Core;
using Orisumi.Capture.Segments;

namespace Orisumi.Cli.Capture;

internal static class CaptureStartup
{
    internal static async Task Start(Instance instance, ICollectorJobs jobs, TextWriter output, CancellationToken token,
        string? baseDirectory = null)
    {
        var store = instance.Store;
        using var guard = Store.WaitLock(store.AppLock);
        SegmentContract.RequireCurrent(store);
        var managedHost = CheckoutHost(baseDirectory ?? AppContext.BaseDirectory);
        var sources = Platforms.Collectors(Platforms.CurrentRid);
        if (managedHost is null || Directory.Exists(store.BrowserExtension))
            ChromeExtension.CheckConfiguration(ChromeExtension.DirectoryFor(instance), instance);
        await jobs.StopAll(token, sources);

        try
        {
            var enabled = sources.Where(store.CollectorEnabled).ToArray();
            foreach (var source in enabled)
            {
                var spec = JobSpec.For(store, source, Commands.HostBuild, managedHost);
                var registration = await jobs.StartStopped(source, spec, token);
                output.WriteLine($"Started {registration}");
            }
            await jobs.WaitUntilRunning(enabled, token);
        }
        catch
        {
            try { await jobs.StopAll(CancellationToken.None); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException) { await output.WriteLineAsync($"Capture cleanup: {error.Message}"); }
            throw;
        }
    }

    private static string? CheckoutHost(string baseDirectory)
    {
        var host = Path.Combine(baseDirectory, "orisumi.dll");
        if (!File.Exists(host)) return null;
        for (var directory = new DirectoryInfo(baseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Orisumi.slnx")))
                return DirectoryPaths.Contains(Path.Combine(directory.FullName, "Host", "Cli"), baseDirectory) ? host : null;
        return null;
    }

    internal static async Task Stop(Instance instance, ICollectorJobs jobs, TextWriter output, CancellationToken token)
    {
        using var guard = Store.WaitLock(instance.Store.AppLock);
        await jobs.StopAll(token);
        output.WriteLine($"Stopped capture for {instance.Name}");
    }
}
