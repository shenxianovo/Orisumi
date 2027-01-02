using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Orisumi.App;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Orisumi.Gui;

/// Today's capture, as the macOS window shows it. The frame, the title bar and the questions are the system's, the rest
/// is DayPage's. Like the tray it holds no capture logic: the day comes from `capture today`, start and stop call the CLI.
internal sealed class MainWindow : IDisposable
{
    private const uint Posted = PInvoke.WM_APP + 1, Forward = PInvoke.WM_APP + 2, IntervalMs = 10_000;
    private const int MinWidth = 780, MinHeight = 570;
    private static MainWindow? current;

    private readonly AppConfiguration configuration;
    private readonly Cli cli;
    private readonly Shell shell = Shell.Open(AppContext.BaseDirectory, Native.UiLanguages());
    private readonly Look look = Look.Open(AppContext.BaseDirectory);
    private readonly Painter painter;
    private readonly DayPage page;
    private readonly TrayIcons icons;
    private readonly string title;
    private HWND window;
    private Today? today;
    private string? error;
    private Task? reading;
    private bool busy, dark, minimized, tracking, failed, declined, guided, mayInstall;
    private Guide? guide;
    private GuideCard? card;

    internal MainWindow(AppConfiguration configuration)
    {
        this.configuration = configuration;
        cli = new Cli(configuration);
        var instance = configuration.InstanceName();
        title = Shell.Title(instance);
        painter = new(Path.Combine(AppContext.BaseDirectory, "Archivo.ttf"), shell.LanguageName);
        page = new(painter, shell, look) { Start = () => Perform("start"), Stop = ConfirmStop, Refresh = () => _ = Refresh(), Show = Show, Install = Install, Later = PutOff };
        icons = new TrayIcons(Path.Combine(AppContext.BaseDirectory, "AppIcon.png"), tagged: instance is not (null or "" or "prod"));
        current = this;
        Create();
        SynchronizationContext.SetSynchronizationContext(new Context(window));
        _ = Refresh();
    }

    private unsafe void Create()
    {
        const WINDOW_STYLE style = WINDOW_STYLE.WS_OVERLAPPEDWINDOW;
        var module = PInvoke.GetModuleHandle((PCWSTR)null);
        fixed (char* name = "Orisumi.Window", words = title)
        {
            var type = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = &Procedure, hInstance = module, lpszClassName = name, hCursor = PInvoke.LoadCursor(default, PInvoke.IDC_ARROW),
            };
            if (PInvoke.RegisterClassEx(&type) == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            var made = PInvoke.CreateWindowEx(0, name, words, style, PInvoke.CW_USEDEFAULT, PInvoke.CW_USEDEFAULT, 0, 0, default, default, module, null);
            if (made.IsNull) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            window = made;
            // The monitor it opens on, and with it the scale, is known only now.
            var dpi = PInvoke.GetDpiForWindow(made);
            var frame = Outer(1000, 620, dpi);
            PInvoke.SetWindowPos(made, default, 0, 0, frame.Width, frame.Height, SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
            foreach (var (size, metric) in new[] { (PInvoke.ICON_BIG, 11 /* SM_CXICON */), (PInvoke.ICON_SMALL, Native.SM_CXSMICON) })
                PInvoke.SendMessage(made, PInvoke.WM_SETICON, size, icons.Get(Health.Ok, Native.GetSystemMetricsForDpi(metric, dpi)));
            FollowSystem(made);
        }
    }

    internal unsafe int Run()
    {
        PInvoke.ShowWindow(window, SHOW_WINDOW_CMD.SW_SHOW);
        PInvoke.SetForegroundWindow(window);
        PInvoke.SetTimer(window, 1, IntervalMs, null);
        MSG message;
        while (PInvoke.GetMessage(&message, default, 0, 0) > 0)
        {
            PInvoke.TranslateMessage(&message);
            PInvoke.DispatchMessage(&message);
        }
        return failed ? 1 : 0;
    }

    /// Called on another thread.
    internal void ComeForward() => PInvoke.PostMessage(window, Forward, default, default);

    // Capture

    private Task Refresh() => reading ??= Read();

    private async Task Read()
    {
        // Leaves at once, so `reading` is set before the end of this clears it.
        await Task.Yield();
        try { (today, error) = (await Task.Run(cli.Today), null); Follow(today); }
        // Whatever it was, the last state must not stay on show as if it were the present one.
        catch (Exception problem) { (today, error) = (null, problem.Message); }
        reading = null;
        Redraw();
    }

    private async void Perform(string action)
    {
        if (busy) return;
        (busy, declined) = (true, false);
        Redraw();
        string? problem = null;
        try { await cli.Capture(action); }
        catch (DeclinedException) { declined = true; }
        catch (CliException failure) { problem = failure.Message; }
        // A reading already under way may be from before the command.
        if (reading is { } earlier) await earlier;
        await Refresh();
        busy = false;
        Redraw();
        if (problem is not null) Ask($"{shell.Say("failed")}\n\n{problem}", Native.MB_ICONWARNING);
    }

    private void Follow(Today today)
    {
        var chrome = GuideCard.Chrome() is not null;
        mayInstall = chrome && today.Extension is not null;
        guided |= File.Exists(Guide.Done(today));
        guide = guided ? null : Guide.Of(today, chrome);
        if (guide is { Next: null }) FinishGuide();
    }

    /// The last step is left for later: its card goes too.
    private void PutOff()
    {
        card?.Dispose();
        card = null;
        FinishGuide();
    }

    private void FinishGuide()
    {
        (guide, guided) = (null, true);
        if (today is not null)
        {
            try { File.Create(Guide.Done(today)).Dispose(); }
            // Asked again the next time the window opens.
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
        }
        Redraw();
    }

    private void Install()
    {
        if (today?.Extension is not { } files || GuideCard.Chrome() is not { } chrome) return;
        card?.Dispose();
        try { card = new(shell, look, dark, chrome, files, Connected, () => { card = null; ComeForward(); }); }
        catch (System.ComponentModel.Win32Exception problem) { Ask($"{shell.Say("failed")}\n\n{problem.Message}", Native.MB_ICONWARNING); }
    }

    private async Task<bool> Connected()
    {
        await Refresh();
        return today is not null && today.Collectors.Exists(source => source is { Name: "browser", SinceUtcMs: not null });
    }

    private void ConfirmStop()
    {
        if (Ask($"{shell.Say("stop_title")}\n\n{shell.Say("stop_note")}", Native.MB_YESNO | Native.MB_ICONWARNING | Native.MB_DEFBUTTON2) == Native.IDYES) Perform("stop");
    }

    private int Ask(string words, uint kind) => Native.MessageBoxW(window, words, title, kind);

    private void Show(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception problem) { Ask($"{shell.Say("failed")}\n\n{problem.Message}", Native.MB_ICONWARNING); }
    }

    // Messages

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static LRESULT Procedure(HWND window, uint message, WPARAM w, LPARAM l)
    {
        if (current is { failed: false } main)
        {
            // An exception must not cross into Windows. The window can't tell what is still right after one, so it ends.
            try { if (main.Handle(window, message, w, l)) return default; }
            catch (Exception problem)
            {
                main.failed = true;
                Record(main.configuration, problem);
                Native.MessageBoxW(window, problem.Message, main.title, Native.MB_ICONERROR);
                PInvoke.PostQuitMessage(1);
            }
        }
        return PInvoke.DefWindowProc(window, message, w, l);
    }

    private unsafe bool Handle(HWND window, uint message, WPARAM w, LPARAM l)
    {
        switch (message)
        {
            case PInvoke.WM_PAINT: Draw(window); return true;
            case PInvoke.WM_ERASEBKGND: return true;
            case PInvoke.WM_SIZE:
                var was = minimized;
                minimized = w == PInvoke.SIZE_MINIMIZED;
                // Minimized, the window stops reading; restored, it reads at once.
                if (was && !minimized) _ = Refresh();
                Redraw();
                return true;
            case PInvoke.WM_GETMINMAXINFO:
                var least = Outer(MinWidth, MinHeight, PInvoke.GetDpiForWindow(window));
                ((MINMAXINFO*)l.Value)->ptMinTrackSize = new(least.Width, least.Height);
                return true;
            case PInvoke.WM_DPICHANGED:
                var place = *(RECT*)l.Value;
                PInvoke.SetWindowPos(window, default, place.X, place.Y, place.Width, place.Height, SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
                return true;
            case PInvoke.WM_SETTINGCHANGE: FollowSystem(window); Redraw(); return true;
            case PInvoke.WM_TIMER: if (!minimized && !busy) _ = Refresh(); return true;
            case PInvoke.WM_MOUSEMOVE:
                if (!tracking)
                {
                    var leaving = new TRACKMOUSEEVENT { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = TRACKMOUSEEVENT_FLAGS.TME_LEAVE, hwndTrack = window };
                    tracking = PInvoke.TrackMouseEvent(&leaving);
                }
                if (page.PointAt(Point(l))) Redraw();
                return true;
            case PInvoke.WM_MOUSELEAVE:
                tracking = false;
                if (page.PointAt(null)) Redraw();
                return true;
            case PInvoke.WM_LBUTTONDOWN or PInvoke.WM_LBUTTONDBLCLK:
                PInvoke.SetCapture(window);
                if (page.Press(Point(l))) Redraw();
                return true;
            case PInvoke.WM_LBUTTONUP:
                PInvoke.ReleaseCapture();
                if (page.Release(Point(l))) Redraw();
                return true;
            case PInvoke.WM_KEYDOWN:
                var key = (ConsoleKey)w.Value;
                bool Held(VIRTUAL_KEY one) => PInvoke.GetKeyState((int)one) < 0;
                if (key == ConsoleKey.F5 || key == ConsoleKey.R && Held(VIRTUAL_KEY.VK_CONTROL)) _ = Refresh();
                else if (page.Key(key, Held(VIRTUAL_KEY.VK_SHIFT))) Redraw();
                else return false;
                return true;
            case Posted: Context.Run(); return true;
            case Forward:
                PInvoke.ShowWindow(window, PInvoke.IsIconic(window) ? SHOW_WINDOW_CMD.SW_RESTORE : SHOW_WINDOW_CMD.SW_SHOW);
                PInvoke.SetForegroundWindow(window);
                return true;
            case PInvoke.WM_DESTROY: PInvoke.PostQuitMessage(0); return true;
            default: return false;
        }
    }

    private unsafe void Draw(HWND window)
    {
        RECT size;
        PInvoke.GetClientRect(window, &size);
        PInvoke.ValidateRect(window, (RECT*)null);
        if (size.Width == 0 || size.Height == 0) return;
        var kept = painter.Draw(window, new(size.Width, size.Height), PInvoke.GetDpiForWindow(window) / 96f,
            all => page.Draw(all, today, error, configuration.Cli, busy, dark, guide, declined, mayInstall));
        if (!kept || page.Moving) Redraw();
    }

    private unsafe void Redraw()
    {
        // No window here means every window on the desktop, and the first messages come before there is one.
        if (!window.IsNull) PInvoke.InvalidateRect(window, (RECT*)null, false);
    }

    private PointF Point(LPARAM l)
    {
        var scale = PInvoke.GetDpiForWindow(window) / 96f;
        return new((short)(l.Value & 0xffff) / scale, (short)(l.Value >> 16 & 0xffff) / scale);
    }

    /// The frame's size around a page of this size.
    private static unsafe Size Outer(int width, int height, uint dpi)
    {
        var area = new RECT { right = width * (int)dpi / 96, bottom = height * (int)dpi / 96 };
        PInvoke.AdjustWindowRectExForDpi(&area, WINDOW_STYLE.WS_OVERLAPPEDWINDOW, false, 0, dpi);
        return new(area.Width, area.Height);
    }

    /// Light or dark, and whether things move, as the person set up Windows. The title bar takes the floor's paint, from Windows 11 on.
    private unsafe void FollowSystem(HWND window)
    {
        using var personal = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        dark = personal?.GetValue("AppsUseLightTheme") is 0;
        BOOL moves = true, night = dark;
        PInvoke.SystemParametersInfo(SYSTEM_PARAMETERS_INFO_ACTION.SPI_GETCLIENTAREAANIMATION, 0, &moves, 0);
        page.Still = !moves;
        var side = dark ? look.Dark : look.Light;
        uint Reference(Paint paint) => (uint)MathF.Round(paint.Red * 255) | (uint)MathF.Round(paint.Green * 255) << 8 | (uint)MathF.Round(paint.Blue * 255) << 16;
        uint ground = Reference(side.Far), ink = Reference(side.Ink);
        PInvoke.DwmSetWindowAttribute(window, DWMWINDOWATTRIBUTE.DWMWA_USE_IMMERSIVE_DARK_MODE, &night, (uint)sizeof(BOOL));
        PInvoke.DwmSetWindowAttribute(window, DWMWINDOWATTRIBUTE.DWMWA_CAPTION_COLOR, &ground, sizeof(uint));
        PInvoke.DwmSetWindowAttribute(window, DWMWINDOWATTRIBUTE.DWMWA_TEXT_COLOR, &ink, sizeof(uint));
    }

    /// Nothing else says why the window went away.
    internal static void Record(AppConfiguration configuration, Exception problem)
    {
        if (configuration.Store is not { } store) return;
        try
        {
            var logs = Path.Combine(store, "logs");
            Directory.CreateDirectory(logs);
            File.AppendAllText(Path.Combine(logs, "window.err.log"), $"{DateTimeOffset.Now:O} {problem}\n");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        current = null;
        card?.Dispose();
        painter.Dispose();
        icons.Dispose();
    }

    /// Brings what follows an `await` back to the window's thread.
    private sealed class Context(HWND window) : SynchronizationContext
    {
        private static readonly ConcurrentQueue<(SendOrPostCallback Do, object? With)> waiting = new();

        public override void Post(SendOrPostCallback callback, object? state)
        {
            waiting.Enqueue((callback, state));
            PInvoke.PostMessage(window, Posted, default, default);
        }

        internal static void Run() { while (waiting.TryDequeue(out var next)) next.Do(next.With); }
    }
}
