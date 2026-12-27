using System.Diagnostics;
using Orisumi.App;

AppConfiguration configuration;
try { configuration = AppConfiguration.Parse(args, Environment.ProcessPath!); }
catch (ArgumentException error)
{
    Native.MessageBoxW(0, error.Message, "Orisumi", Native.MB_ICONERROR);
    return 2;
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
