using Orisumi.App;

namespace Orisumi.Gui;

internal static class Program
{
    /// Started by the tray with its `--cli` and `--store`; one window per instance and user session.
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

        MainWindow window;
        try { window = new(configuration); }
        catch (Exception problem)
        {
            MainWindow.Record(configuration, problem);
            Native.MessageBoxW(0, problem.Message, "Orisumi", Native.MB_ICONERROR);
            return 1;
        }
        using (window)
        {
            // A second start sets the event and leaves; this one comes forward. Closing the window ends the process.
            new Thread(() => { while (show.WaitOne()) window.ComeForward(); }) { IsBackground = true }.Start();
            return window.Run();
        }
    }
}
