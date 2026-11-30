using Microsoft.UI.Xaml;
using Orisumi.App;

namespace Orisumi.Gui;

public partial class App : Application
{
    private readonly AppConfiguration configuration;
    private readonly EventWaitHandle show;

    internal App(AppConfiguration configuration, EventWaitHandle show)
    {
        this.configuration = configuration;
        this.show = show;
        // Nothing else records why the window went away; Windows Error Reporting keeps only XAML's stowed exception.
        UnhandledException += (_, error) => Record(error.Exception);
        InitializeComponent();
    }

    private void Record(Exception error)
    {
        if (configuration.Store is not { } store) return;
        try
        {
            var logs = Path.Combine(store, "logs");
            Directory.CreateDirectory(logs);
            File.AppendAllText(Path.Combine(logs, "window.err.log"), $"{DateTimeOffset.Now:O} {error}\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        MainWindow window;
        try { window = new MainWindow(configuration); }
        catch (Exception error) { Record(error); throw; }
        window.Activate();
        // A second start sets the event and leaves; this one comes forward. Closing the window ends the process.
        var dispatcher = window.DispatcherQueue;
        new Thread(() => { while (show.WaitOne()) dispatcher.TryEnqueue(window.BringToFront); }) { IsBackground = true }.Start();
    }
}
