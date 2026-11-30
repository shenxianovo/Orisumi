using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Orisumi.App;

namespace Orisumi.Gui;

internal static class Program
{
    /// Started by the tray with its `--cli` and `--store`; one window per instance and user session.
    [STAThread]
    private static int Main(string[] args)
    {
        AppConfiguration configuration;
        try { configuration = AppConfiguration.Parse(args, Environment.ProcessPath!); }
        catch (ArgumentException error)
        {
            Native.MessageBoxW(0, error.Message, "Orisumi", Native.MB_ICONERROR);
            return 2;
        }

        using var single = new Mutex(true, $@"Local\Orisumi.Window.{configuration.Key}", out var first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\Orisumi.Window.{configuration.Key}.Show");
        if (!first)
        {
            // Started from a click, this process may take the foreground; the open window needs that right to come forward.
            Native.AllowSetForegroundWindow(-1); // ASFW_ANY
            show.Set();
            return 0;
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(parameters =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App(configuration, show);
        });
        return 0;
    }
}
