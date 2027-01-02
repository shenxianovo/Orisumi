using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Orisumi.App;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.Com;
using Windows.Win32.System.Memory;
using Windows.Win32.System.Ole;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Orisumi.Gui;

/// A small card under Chrome's window: how to get to its extensions page, and the folder to drag onto it. It follows that
/// window, and goes by itself once the extension is connected or the window is closed. Made and used on the window's thread.
internal sealed class GuideCard : IDisposable
{
    private const int Width = 520, Height = 104, StepMs = 33, AskMs = 2000, SlowMs = 5000;
    private const string Page = "chrome://extensions";
    private static readonly RectangleF Tile = new(16, 16, 72, 72), Cross = new(484, 12, 24, 24);
    private static GuideCard? current;
    private static bool registered;

    private readonly Shell shell;
    private readonly Look look;
    private readonly Look.Side side;
    private readonly Painter painter;
    private readonly Extension files;
    private readonly Func<Task<bool>> connected;
    private readonly Action done;
    private readonly Stopwatch since = Stopwatch.StartNew();
    private HWND window;
    private bool seen, asking, dragging, over, finished;
    private long asked;

    /// `done` runs after the extension connected and the card said so.
    internal GuideCard(Shell shell, Look look, bool dark, string chrome, Extension files, Func<Task<bool>> connected, Action done)
    {
        (this.shell, this.look, side, this.files, this.connected, this.done) = (shell, look, dark ? look.Dark : look.Light, files, connected, done);
        Process.Start(new ProcessStartInfo(chrome, ["--new-window"]) { UseShellExecute = false })?.Dispose();
        painter = new(Path.Combine(AppContext.BaseDirectory, "Archivo.ttf"), shell.LanguageName);
        current = this;
        Create();
        // Chrome on Windows opens an empty tab for its own pages when another program asks for them, so the address is there to paste.
        Copy(Page);
    }

    /// Where Chrome is installed, if it is.
    internal static string? Chrome()
    {
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe";
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var paths = root.OpenSubKey(key);
            if (paths?.GetValue(null) is string path && File.Exists(path.Trim('"'))) return path.Trim('"');
        }
        return null;
    }

    private unsafe void Create()
    {
        var module = PInvoke.GetModuleHandle((PCWSTR)null);
        fixed (char* name = "Orisumi.Card", title = "Orisumi")
        {
            if (!registered)
            {
                var type = new WNDCLASSEXW { cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = &Procedure, hInstance = module, lpszClassName = name, hCursor = PInvoke.LoadCursor(default, PInvoke.IDC_ARROW) };
                if (PInvoke.RegisterClassEx(&type) == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                registered = true;
            }
            window = PInvoke.CreateWindowEx(WINDOW_EX_STYLE.WS_EX_TOPMOST | WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | WINDOW_EX_STYLE.WS_EX_NOACTIVATE,
                name, title, WINDOW_STYLE.WS_POPUP, 0, 0, Width, Height, default, default, module, null);
        }
        if (window.IsNull) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        PInvoke.SetTimer(window, 1, StepMs, null);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static LRESULT Procedure(HWND window, uint message, WPARAM w, LPARAM l)
    {
        // An exception must not cross into Windows. Without the card the page still says what is left to do.
        try { if (current is { } card && card.window == window && card.Handle(message, l)) return default; }
        catch (Exception) { current?.Dispose(); return default; }
        return PInvoke.DefWindowProc(window, message, w, l);
    }

    private unsafe bool Handle(uint message, LPARAM l)
    {
        switch (message)
        {
            case PInvoke.WM_ERASEBKGND: return true;
            case PInvoke.WM_PAINT: Draw(); return true;
            case PInvoke.WM_TIMER: if (!dragging) Follow(); return true;
            case PInvoke.WM_SETCURSOR:
                Point at;
                if (!PInvoke.GetCursorPos(&at) || !PInvoke.ScreenToClient(window, &at)) return false;
                var spot = new PointF(at.X / Scale, at.Y / Scale);
                if (!Cross.Contains(spot) && (finished || !Tile.Contains(spot))) return false;
                PInvoke.SetCursor(PInvoke.LoadCursor(default, PInvoke.IDC_HAND));
                return true;
            case PInvoke.WM_MOUSEMOVE:
                var hand = Cross.Contains(Point(l));
                if (hand != over) { over = hand; PInvoke.InvalidateRect(window, (RECT*)null, false); }
                return true;
            case PInvoke.WM_LBUTTONDOWN:
                if (!finished && Tile.Contains(Point(l))) Drag();
                return true;
            case PInvoke.WM_LBUTTONUP:
                if (Cross.Contains(Point(l))) Dispose();
                return true;
            default: return false;
        }
    }

    private float Scale => PInvoke.GetDpiForWindow(window) / 96f;

    private PointF Point(LPARAM l) => new((short)(l.Value & 0xffff) / Scale, (short)(l.Value >> 16 & 0xffff) / Scale);

    private async void Follow()
    {
        // Nothing else would catch it: this returns to the window's loop.
        try { await Step(); }
        catch (Exception) { Dispose(); }
    }

    private async Task Step()
    {
        if (finished) return;
        if (Front() is { } frame)
        {
            seen = true;
            Place(frame);
        }
        // Chrome may be slow to open. Minimized or closed, there is nothing to do a step in.
        else if (seen) { Dispose(); return; }
        else if (since.ElapsedMilliseconds > SlowMs) Place(null);
        if (asking || since.ElapsedMilliseconds - asked < AskMs) return;
        (asking, asked) = (true, since.ElapsedMilliseconds);
        var there = await connected();
        asking = false;
        // A drag still needs its window. The next question comes after it.
        if (!there || window.IsNull || dragging) return;
        finished = true;
        Redraw();
        await Task.Delay(2000);
        if (window.IsNull) return;
        Dispose();
        done();
    }

    /// Chrome's front window. Other programs made with its parts have windows of the same class.
    private static unsafe RECT? Front()
    {
        HWND one = default;
        fixed (char* type = "Chrome_WidgetWin_1")
            while (!(one = PInvoke.FindWindowEx(default, one, type, null)).IsNull)
            {
                RECT frame;
                if (!PInvoke.IsWindowVisible(one) || PInvoke.IsIconic(one) || !PInvoke.GetWindowRect(one, &frame) || frame.Width < 300 || frame.Height < 200) continue;
                uint id;
                PInvoke.GetWindowThreadProcessId(one, &id);
                try
                {
                    using var process = Process.GetProcessById((int)id);
                    if (process.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase)) return frame;
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { } // It has just ended.
            }
        return null;
    }

    /// Under the window, or on its lower edge where the screen ends there.
    private unsafe void Place(RECT? under)
    {
        RECT at = under ?? default;
        var monitor = PInvoke.MonitorFromRect(&at, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (!PInvoke.GetMonitorInfo(monitor, &info)) return;
        var screen = info.rcWork;
        int wide = (int)(Width * Scale), tall = (int)(Height * Scale), gap = (int)(10 * Scale);
        if (under is null) at = new RECT { left = screen.X + screen.Width / 2, right = screen.X + screen.Width / 2, top = screen.Y, bottom = screen.Y + screen.Height / 2 };
        var x = Math.Clamp(at.left + at.Width / 2 - wide / 2, screen.left + gap, Math.Max(screen.left + gap, screen.right - wide - gap));
        var y = at.bottom + gap + tall <= screen.bottom ? at.bottom + gap : Math.Min(at.bottom, screen.bottom) - tall - gap;
        PInvoke.SetWindowPos(window, default, x, y, wide, tall, SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW);
    }

    private unsafe void Redraw()
    {
        if (!window.IsNull) PInvoke.InvalidateRect(window, (RECT*)null, false);
    }

    private unsafe void Draw()
    {
        RECT size;
        PInvoke.GetClientRect(window, &size);
        PInvoke.ValidateRect(window, (RECT*)null);
        if (size.Width > 0 && !painter.Draw(window, new(size.Width, size.Height), Scale, Face)) Redraw();
    }

    private void Face(SizeF size)
    {
        painter.Fill(new(default, size), side.Far);
        painter.Frame(new(default, size), side.Edge);
        if (finished)
        {
            painter.Write(shell.Say("card_done"), 16, 48, 16, side.Ink, 700);
            painter.Write(shell.Say("card_done_note"), 16, 70, 12, side.Muted);
            return;
        }
        painter.Frame(Tile, look.Now, 2, dashed: true);
        if (!dragging) Folder(new(30, 34));
        painter.Write(shell.Say("card_paste"), 104, 36, 15, side.Ink, 700, 372);
        painter.Paragraph(files.Refused ? shell.Say("card_paste_remove_note") : shell.Say("card_paste_note"), 104, 44, 12, side.Muted, 372);
        foreach (var (from, to) in new[] { (new Vector2(491, 19), new Vector2(501, 29)), (new Vector2(501, 19), new Vector2(491, 29)) })
            painter.Rule(from, to, 1.5f, over ? side.Ink : side.Muted);
    }

    private void Folder(Vector2 at)
    {
        Paint front = look.Now, back = front.Mixed(Paint.Shade, 0.22f);
        painter.Shape(back, at, at + new Vector2(16, 0), at + new Vector2(21, 6), at + new Vector2(44, 6), at + new Vector2(44, 34), at + new Vector2(0, 34));
        painter.Shape(front, at + new Vector2(0, 11), at + new Vector2(44, 11), at + new Vector2(44, 36), at + new Vector2(0, 36));
    }

    /// The folder itself, as if dragged from the Explorer. Runs until it is dropped.
    private unsafe void Drag()
    {
        IShellItem* item = null;
        IDataObject* data = null;
        dragging = true;
        Redraw();
        try
        {
            var kind = IShellItem.IID_Guid;
            fixed (char* path = files.Directory) PInvoke.SHCreateItemFromParsingName(path, null, &kind, (void**)&item).ThrowOnFailure();
            Guid handler = PInvoke.BHID_DataObject, wanted = IDataObject.IID_Guid;
            item->BindToHandler(null, &handler, &wanted, (void**)&data);
            DROPEFFECT effect;
            PInvoke.SHDoDragDrop(window, data, null, DROPEFFECT.DROPEFFECT_COPY | DROPEFFECT.DROPEFFECT_LINK, &effect);
        }
        finally
        {
            if (data is not null) data->Release();
            if (item is not null) item->Release();
            dragging = false;
            Redraw();
        }
    }

    /// Another program may hold the clipboard for a moment. The card names the address too.
    private unsafe void Copy(string words)
    {
        const uint unicode = 13; // CF_UNICODETEXT
        var tries = 0;
        while (!PInvoke.OpenClipboard(window))
        {
            if (++tries == 5) return;
            Thread.Sleep(20);
        }
        try
        {
            PInvoke.EmptyClipboard();
            var memory = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, (nuint)(words.Length + 1) * sizeof(char));
            var text = new Span<char>(PInvoke.GlobalLock(memory), words.Length + 1);
            words.CopyTo(text);
            text[^1] = '\0';
            PInvoke.GlobalUnlock(memory);
            if (PInvoke.SetClipboardData(unicode, new HANDLE(memory.Value)).IsNull) PInvoke.GlobalFree(memory);
        }
        finally { PInvoke.CloseClipboard(); }
    }

    public void Dispose()
    {
        if (window.IsNull) return;
        var mine = window;
        window = default;
        if (current == this) current = null;
        PInvoke.KillTimer(mine, 1);
        PInvoke.DestroyWindow(mine);
        painter.Dispose();
    }
}
