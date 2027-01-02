using System.Diagnostics;
using Orisumi.App;
using Orisumi.Gui;

AppConfiguration configuration;
try { configuration = AppConfiguration.Parse(args, Environment.ProcessPath!); }
catch (ArgumentException error)
{
    Native.MessageBoxW(0, error.Message, "Orisumi", Native.MB_ICONERROR);
    return 2;
}

if (configuration.IsWindow)
{
    // Dragging out of a window takes a single-threaded apartment.
    var result = 0;
    var thread = new Thread(() =>
    {
        Native.OleInitialize(0);
        result = RunWindow(configuration);
        Native.OleUninitialize();
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    return result;
}

// One icon per instance and user session; a second start (logon task plus a manual one) just leaves.
// Its name is taken until this is closed, so that comes before the new tray starts.
bool replaced;
using (new Mutex(true, $@"Local\Orisumi.App.{configuration.Key}", out var first))
{
    if (!first) return 0;
    using var tray = new Tray(configuration);
    tray.Run();
    replaced = tray.Replaced;
}
if (replaced) Process.Start(new ProcessStartInfo(configuration.Executable) { UseShellExecute = false })?.Dispose();
return 0;

static int RunWindow(AppConfiguration configuration)
{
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
