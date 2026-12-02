using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Orisumi.App;
using Windows.Graphics;
using Windows.System;
using Path = System.IO.Path;

namespace Orisumi.Gui;

/// Today's capture, as the macOS window shows it: what's going on, then today on one time axis with a row per source
/// that opens into its channels, issues and process facts. Like the tray it holds no capture logic: status comes from
/// `capture status --json`, the lanes from `capture coverage`, and start and stop call the CLI.
internal sealed partial class MainWindow : Window
{
    private const double LabelWidth = 190, Indent = 30;

    private readonly AppConfiguration configuration;
    private readonly Cli cli;
    private readonly nint handle;
    private readonly TrayIcons icons;
    private readonly double scale;
    private readonly StackPanel page = new() { Spacing = 22, Padding = new Thickness(28, 24, 28, 24) };
    private readonly Dictionary<string, Control> focusable = [];
    private readonly DispatcherQueueTimerSet timers;
    private CaptureStatus? status;
    private CoverageReport? coverage;
    /// When the coverage was read: the lanes end there and move on with the next reading.
    private long coverageNow;
    private long? coverageDay;
    private string? statusError, coverageError;
    private Task? statusCall, coverageCall;
    private bool busy, minimized, dialogOpen, menuOpen;
    /// Rows the user opened or closed. The others are open while their source needs attention; a source that starts
    /// needing attention drops its choice and opens.
    private readonly Dictionary<string, bool> overrides = [];
    private HashSet<string> attention = [];
    /// The words and structure on the page. Rebuilding drops a text selection, an open tooltip and keyboard focus, so
    /// the page is rebuilt only when these change; otherwise the updates below refresh what moves with time in place.
    private string? shown;
    private readonly List<Action> updates = [];
    /// Each source's channel lanes from the current coverage, computed once per reading.
    private readonly Dictionary<string, List<Lane>> lanes = [];

    internal MainWindow(AppConfiguration configuration)
    {
        Theme.KeepTypes();
        this.configuration = configuration;
        cli = new Cli(configuration);
        handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var instance = configuration.InstanceName();
        Title = Presentation.Title(instance);
        SystemBackdrop = new MicaBackdrop();
        icons = new TrayIcons(Path.Combine(AppContext.BaseDirectory, "AppIcon.png"), tagged: instance is not (null or "" or "prod"));
        var dpi = Native.GetDpiForWindow(handle);
        AppWindow.SetIcon(Win32Interop.GetIconIdFromIcon(icons.Get(Health.Ok, Native.GetSystemMetricsForDpi(11 /* SM_CXICON */, dpi))));
        scale = dpi / 96.0;
        AppWindow.Resize(new SizeInt32((int)(860 * scale), (int)(600 * scale)));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(680 * scale);
            presenter.PreferredMinimumHeight = (int)(440 * scale);
        }
        AppWindow.Changed += (_, _) => WindowChanged();

        // The page runs up into the title bar, so the backdrop is one surface in light and dark alike.
        ExtendsContentIntoTitleBar = true;
        var titleBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Height = 32, Padding = new(12, 0, 0, 0) };
        titleBar.Children.Add(Mascot(Health.Ok, 16));
        titleBar.Children.Add(new TextBlock { Text = Title, Style = Theme.Style("CaptionTextBlockStyle"), VerticalAlignment = VerticalAlignment.Center });
        var root = new Grid();
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(titleBar);
        var scroller = new ScrollViewer { Content = page, HorizontalScrollMode = ScrollMode.Disabled };
        Grid.SetRow(scroller, 1);
        root.Children.Add(scroller);
        Content = root;
        SetTitleBar(titleBar);
        foreach (var (key, modifiers) in new[] { (VirtualKey.F5, VirtualKeyModifiers.None), (VirtualKey.R, VirtualKeyModifiers.Control) })
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) => { args.Handled = true; Refresh(); };
            root.KeyboardAccelerators.Add(accelerator);
        }
        timers = new DispatcherQueueTimerSet(DispatcherQueue,
            (() => TimeSpan.FromSeconds(5), () => { if (!busy && !minimized) _ = RefreshStatus(); }),
            (() => Timeline.CoverageInterval(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), () =>
            {
                if (!minimized && (!busy || coverageDay != Timeline.Day(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Start))
                    _ = RefreshCoverage();
            }));
        Closed += (_, _) => { timers.Stop(); icons.Dispose(); };
        Render(force: true);
        _ = RefreshStatus();
        _ = RefreshCoverage();
    }

    internal void BringToFront()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
        Native.SetForegroundWindow(handle);
    }

    /// Minimized, the window stops reading; restored, it reads at once.
    private void WindowChanged()
    {
        var now = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (now == minimized) return;
        minimized = now;
        if (!minimized && !busy) { _ = RefreshStatus(); _ = RefreshCoverage(); }
    }

    // Reading

    private void Refresh()
    {
        if (!busy) _ = Task.WhenAll(RefreshStatus(), RefreshCoverage());
    }

    private Task RefreshStatus()
    {
        if (statusCall is { } running) return running;
        var call = ReadStatus();
        if (!call.IsCompleted) statusCall = call;
        return call;
    }

    private async Task ReadStatus()
    {
        try
        {
            status = await cli.Status();
            lanes.Clear();
            statusError = null;
            Attend();
        }
        catch (Exception error) when (error is CliException or JsonException)
        {
            status = null;
            statusError = error.Message;
        }
        finally { statusCall = null; }
        Render();
    }

    private Task RefreshCoverage()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var day = Timeline.Day(now).Start;
        if (coverageDay != day)
        {
            coverageDay = day;
            coverageNow = now;
            coverage = null;
            coverageError = null;
            lanes.Clear();
            Render();
        }
        else if (coverageCall is { } running) return running;
        var call = ReadCoverage(day, now);
        coverageCall = call.IsCompleted ? null : call;
        return call;
    }

    private async Task ReadCoverage(long day, long now)
    {
        try
        {
            var result = await cli.Coverage(day, Math.Max(day + 1, now));
            if (day != coverageDay) return;
            coverage = result;
            coverageNow = now;
            coverageError = null;
            lanes.Clear();
            Attend();
        }
        catch (Exception error) when (error is CliException or JsonException)
        {
            if (day != coverageDay) return;
            coverage = null;
            coverageError = error.Message;
            lanes.Clear();
        }
        finally { if (day == coverageDay) coverageCall = null; }
        Render();
    }

    private async void Perform(string action)
    {
        if (busy) return;
        busy = true;
        Render();
        string? failure = null;
        try { await cli.Capture(action); }
        catch (CliException error) { failure = error.Message; }
        // A reading already in flight may predate the command.
        if (statusCall is { } reading) await reading;
        if (coverageCall is { } drawing) await drawing;
        // Busy until both readings after the command are in: an older one would offer Start again.
        await Task.WhenAll(ReadStatus(), RefreshCoverage());
        busy = false;
        Render();
        if (failure is not null) await Ask("Capture command failed", failure, null, "OK");
    }

    private async void ConfirmStop()
    {
        if (await Ask($"Stop capture for {Title}?", Presentation.StopExplanation, "Stop Capture", "Cancel")) Perform("stop");
    }

    private bool MayStart => status is { Collectors.Count: > 0 } && !busy;
    private bool MayStop => status is not null && Presentation.AnyLoaded(status) && !busy;
    private string StartTitle => status is not null && Presentation.AnyLoaded(status) ? "Restart Capture" : "Start Capture";

    // Page

    private void Render(bool force = false)
    {
        // Rebuilding would close the open menu; it renders when it closes.
        if (menuOpen) return;
        var signature = Signature();
        if (!force && signature == shown)
        {
            foreach (var update in updates) update();
            return;
        }
        shown = signature;
        updates.Clear();
        // Rebuilding drops keyboard focus; put it back on the control that stands in the same place.
        var focused = Content.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control { Tag: string tag } ? tag : null;
        focusable.Clear();
        page.Children.Clear();
        page.VerticalAlignment = VerticalAlignment.Top;

        // Without the status there is nothing to show; without coverage only the lanes are missing.
        if (statusError is { } error) Unavailable(error);
        else if (status is null) Placeholder(new ProgressRing { IsActive = true, Width = 32, Height = 32 }, "Reading capture status…", null);
        else if (status.Collectors.Count == 0)
            Placeholder(Mascot(Health.Ok, 72), "No sources installed", "Deploy Orisumi with orisumi-dev deploy, then start capture.");
        else Overview(status);

        if (focused is not null && focusable.TryGetValue(focused, out var control)) control.Focus(FocusState.Programmatic);
    }

    /// Everything on the page but the diagnostics line and the marks on the lanes, which change with time.
    private string Signature()
    {
        var text = new StringBuilder().Append(busy).Append('|').Append(statusError).Append('|').Append(coverageError).Append('|')
            .Append(coverageDay).Append('|').Append(coverage is not null).Append('|');
        if (status is null) return text.ToString();
        var now = status.GeneratedAtUtcMs;
        text.Append(Timeline.Headline(status, Lanes)).Append('|').Append(Explanation(status)).Append('|').Append(Footer(status));
        foreach (var collector in status.Collectors)
        {
            var lanes = Lanes(collector);
            text.Append('|').Append(collector.Name).Append(Timeline.SeverityOf(collector, lanes)).Append(Caption(collector, now, lanes).Text);
            if (!IsExpanded(collector)) continue;
            text.Append("+");
            text.Append(string.Join(';', Presentation.ProblemSentences(collector, now)))
                .Append(string.Join(';', lanes.Select(lane => $"{lane.Id}={lane.CurrentProblem}")))
                .Append(string.Join(';', Presentation.RecentIssues(collector).Take(5)));
        }
        return text.ToString();
    }

    private void Unavailable(string error)
    {
        var content = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(Selectable(error, Theme.Secondary, center: true));
        var path = Selectable(configuration.Cli, Theme.Tertiary, center: true, size: 12);
        path.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        content.Children.Add(path);
        var retry = Focusable(new Button { Content = "Try Again", HorizontalAlignment = HorizontalAlignment.Center, IsEnabled = !busy, Margin = new(0, 8, 0, 0) }, "retry");
        retry.Click += (_, _) => Refresh();
        content.Children.Add(retry);
        Placeholder(Mascot(Health.Unavailable, 72), "Can't read Orisumi's status", content);
    }

    private void Placeholder(UIElement image, string title, object? detail)
    {
        var panel = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 520, Margin = new(0, 80, 0, 0) };
        if (image is FrameworkElement element) element.HorizontalAlignment = HorizontalAlignment.Center;
        panel.Children.Add(image);
        panel.Children.Add(new TextBlock { Text = title, Style = Theme.Style("SubtitleTextBlockStyle"), HorizontalAlignment = HorizontalAlignment.Center });
        if (detail is UIElement child) panel.Children.Add(child);
        else if (detail is string text) panel.Children.Add(Selectable(text, Theme.Secondary, center: true));
        page.Children.Add(panel);
    }

    /// The tray's mascot, with its instance tag; faded while the status can't be read.
    private Image Mascot(Health health, double size)
    {
        var pixels = (int)Math.Round(size * scale);
        var straight = icons.Render(health, pixels);
        var bitmap = new WriteableBitmap(pixels, pixels);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            // WriteableBitmap takes premultiplied BGRA.
            for (var index = 0; index < straight.Length; index += 4)
            {
                var alpha = straight[index + 3];
                for (var channel = 0; channel < 3; channel++) straight[index + channel] = (byte)(straight[index + channel] * alpha / 255);
            }
            stream.Write(straight);
        }
        bitmap.Invalidate();
        return new Image { Source = bitmap, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
    }

    private void Overview(CaptureStatus status)
    {
        page.Children.Add(Header(status));
        var today = new StackPanel { Spacing = 8 };
        today.Children.Add(new TextBlock { Text = "Today", Style = Theme.Style("BodyStrongTextBlockStyle") });
        today.Children.Add(Today(status));
        page.Children.Add(today);
        page.Children.Add(FooterRow(status));
    }

    // Header

    private Grid Header(CaptureStatus status)
    {
        var severity = status.Collectors.Max(collector => Timeline.SeverityOf(collector, Lanes(collector)));
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

        Place(grid, new FontIcon { Glyph = Theme.Glyph(severity), FontSize = 30, Foreground = severity == Severity.Stopped ? Theme.Secondary : Theme.Of(severity),
            VerticalAlignment = VerticalAlignment.Center }, 0);
        var words = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = Timeline.Headline(status, Lanes), Style = Theme.Style("SubtitleTextBlockStyle") });
        if (Explanation(status) is { } explanation)
            words.Children.Add(Selectable(explanation.Text, explanation.Warning ? Theme.Caution : Theme.Secondary, lines: 2));
        Place(grid, words, 1);

        // Restarting runs the collectors again; it can't bring back a channel whose source runs.
        if (Presentation.SeverityOf(status) != Severity.Ok)
        {
            var start = Focusable(new Button { Content = StartTitle, Style = Theme.Style("AccentButtonStyle"), IsEnabled = MayStart,
                VerticalAlignment = VerticalAlignment.Center, Padding = new(16, 7, 16, 7) }, "start");
            start.Click += (_, _) => Perform("start");
            Place(grid, start, 2);
        }

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (busy)
        {
            var ring = new ProgressRing { IsActive = true, Width = 16, Height = 16 };
            ToolTipService.SetToolTip(ring, "Running capture command");
            AutomationProperties.SetName(ring, "Running capture command");
            tools.Children.Add(ring);
        }
        var menu = new MenuFlyout();
        var startItem = new MenuFlyoutItem { Text = StartTitle, IsEnabled = MayStart };
        startItem.Click += (_, _) => Perform("start");
        var stopItem = new MenuFlyoutItem { Text = "Stop Capture…", IsEnabled = MayStop };
        stopItem.Click += (_, _) => ConfirmStop();
        var refreshItem = new MenuFlyoutItem { Text = "Refresh", IsEnabled = !busy, KeyboardAcceleratorTextOverride = "F5" };
        refreshItem.Click += (_, _) => Refresh();
        menu.Opening += (_, _) => menuOpen = true;
        menu.Closed += (_, _) => { menuOpen = false; Render(); };
        menu.Items.Add(startItem);
        menu.Items.Add(stopItem);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(refreshItem);
        var more = Focusable(new Button { Content = new FontIcon { Glyph = "", FontSize = 16 }, Flyout = menu, Padding = new(8) }, "capture");
        ToolTipService.SetToolTip(more, "Start, restart or stop every collector");
        AutomationProperties.SetName(more, "Capture");
        tools.Children.Add(more);
        Place(grid, tools, 3);
        return grid;
    }

    /// The first thing to know beyond the headline: the problem when one source has one, otherwise a channel that is
    /// down although its source is fine.
    private (string Text, bool Warning)? Explanation(CaptureStatus status)
    {
        var now = status.GeneratedAtUtcMs;
        var unhealthy = status.Collectors.Where(collector => Presentation.SeverityOf(collector) is not (Severity.Ok or Severity.Stopped)).ToList();
        if (unhealthy.Count == 1) return (string.Join(" · ", Presentation.ProblemSentences(unhealthy[0], now)), false);
        // A channel's last record only says something about now while its source runs.
        if (unhealthy.Count > 0 || coverage is null) return null;
        var down = status.Collectors.Where(collector => Presentation.SeverityOf(collector) == Severity.Ok)
            .SelectMany(Lanes).Select(lane => lane.CurrentProblem).OfType<string>().ToList();
        return down.Count switch { 0 => null, 1 => (down[0], true), _ => ($"{down.Count} channels unavailable", true) };
    }

    // Today

    private Border Today(CaptureStatus status)
    {
        var now = status.GeneratedAtUtcMs;
        var (dayStart, dayEnd) = Timeline.Day(coverageDay.HasValue ? coverageNow : now);
        var rows = new StackPanel();
        if (coverageError is { } error)
        {
            var failure = new Grid { ColumnSpacing = 8, Margin = new(0, 4, 0, 8) };
            failure.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            failure.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            failure.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Place(failure, new FontIcon { Glyph = Theme.Glyph(Severity.Warning), FontSize = 14, Foreground = Theme.Caution, VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 2, 0, 0) }, 0);
            Place(failure, Selectable($"Can't read today's timeline: {error}", Theme.Secondary, size: 13), 1);
            Place(failure, Link("Try Again", "coverage", !busy, () => _ = RefreshCoverage()), 2);
            rows.Children.Add(failure);
        }
        foreach (var (collector, index) in status.Collectors.Select((collector, index) => (collector, index)))
        {
            if (index > 0) rows.Children.Add(new Rectangle { Height = 1, Fill = Theme.Brush("DividerStrokeColorDefaultBrush"), Margin = new(Indent, 0, 0, 0) });
            var lanes = Lanes(collector);
            rows.Children.Add(SourceRow(collector, now, dayStart, dayEnd, lanes));
            if (IsExpanded(collector)) rows.Children.Add(SourceDetail(status, collector, now, dayStart, dayEnd, lanes));
        }
        var axis = new Grid { ColumnSpacing = 12, Margin = new(0, 4, 0, 0) };
        axis.ColumnDefinitions.Add(new() { Width = new GridLength(LabelWidth) });
        axis.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        Place(axis, new HourAxis(dayStart, dayEnd), 1);
        rows.Children.Add(axis);
        return new Border
        {
            Child = rows, Padding = new(16, 10, 16, 10), CornerRadius = new(8), BorderThickness = new(1),
            Background = Theme.Brush("CardBackgroundFillColorDefaultBrush"), BorderBrush = Theme.Brush("CardStrokeColorDefaultBrush"),
        };
    }

    private List<Lane> Lanes(Collector collector)
    {
        if (coverage is null) return [];
        if (!lanes.TryGetValue(collector.Name, out var result))
            lanes[collector.Name] = result = Timeline.ChannelLanes(coverage, collector.Name, Timeline.Day(coverageNow).Start, coverageNow, collector);
        return result;
    }

    /// The source's state in a few words; a channel that is down shows here while the source itself is fine.
    private static (string Text, Brush Brush) Caption(Collector collector, long now, List<Lane> lanes)
    {
        var severity = Presentation.SeverityOf(collector);
        var down = lanes.Count(lane => lane.CurrentProblem is not null);
        if (severity == Severity.Ok && down > 0) return (down == 1 ? "1 channel unavailable" : $"{down} channels unavailable", Theme.Caution);
        return (Presentation.Summary(collector, now), severity is Severity.Ok or Severity.Stopped ? Theme.Secondary : Theme.Of(severity));
    }

    private bool NeedsAttention(Collector collector) => Timeline.SeverityOf(collector, Lanes(collector)) > Severity.Stopped;

    /// Moves on with each reading that has both the status and coverage; without coverage a channel's state is unknown,
    /// not fine, so a failed reading doesn't count as a recovery.
    private void Attend()
    {
        if (status is null || coverage is null) return;
        var now = status.Collectors.Where(NeedsAttention).Select(collector => collector.Name).ToHashSet();
        foreach (var name in now.Except(attention)) overrides.Remove(name);
        attention = now;
    }

    private bool IsExpanded(Collector collector) =>
        overrides.TryGetValue(collector.Name, out var open) ? open : NeedsAttention(collector);

    private void Toggle(Collector collector)
    {
        overrides[collector.Name] = !IsExpanded(collector);
        Render();
    }

    /// A row in Today: the source's state on the left, its runs on the shared axis on the right.
    private Button SourceRow(Collector collector, long now, long dayStart, long dayEnd, List<Lane> lanes)
    {
        var severity = Timeline.SeverityOf(collector, lanes);
        var open = IsExpanded(collector);
        var (caption, captionBrush) = Caption(collector, now, lanes);

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(LabelWidth) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        label.Children.Add(new FontIcon { Glyph = open ? "" : "", FontSize = 10, Width = 10, Foreground = Theme.Tertiary });
        label.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Theme.Of(severity), VerticalAlignment = VerticalAlignment.Center });
        var words = new StackPanel { Spacing = 1 };
        words.Children.Add(new TextBlock { Text = Presentation.DisplayName(collector.Name), FontWeight = FontWeights.SemiBold });
        words.Children.Add(new TextBlock { Text = caption, FontSize = 12, Foreground = captionBrush, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = LabelWidth - 26 });
        label.Children.Add(words);
        Place(grid, label, 0);
        if (coverage is null && coverageError is null) Place(grid, new ProgressRing { IsActive = true, Width = 16, Height = 16 }, 1);
        else if (coverage is not null)
        {
            var name = collector.Name;
            var track = new Track(dayStart, dayEnd, coverageNow, Timeline.SourceLane(coverage, name, dayStart, dayEnd, coverageNow, collector), 10, Theme.Accent);
            updates.Add(() => { if (coverage is { } report) track.Update(coverageNow, Timeline.SourceLane(report, name, dayStart, dayEnd, coverageNow, status?.Collectors.Find(item => item.Name == name))); });
            Place(grid, track, 1);
        }

        var row = Focusable(new Button
        {
            Content = grid, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new(0, 8, 0, 8), BorderThickness = new(0),
        }, $"row:{collector.Name}");
        // Lightweight styling: no fill or border at rest, a subtle one under the pointer.
        row.Resources["ButtonBackground"] = new SolidColorBrush(Colors.Transparent);
        row.Resources["ButtonBackgroundPointerOver"] = Theme.Brush("SubtleFillColorSecondaryBrush");
        row.Resources["ButtonBackgroundPressed"] = Theme.Brush("SubtleFillColorTertiaryBrush");
        row.Resources["ButtonForegroundPointerOver"] = Theme.Brush("TextFillColorPrimaryBrush");
        row.Resources["ButtonForegroundPressed"] = Theme.Brush("TextFillColorPrimaryBrush");
        AutomationProperties.SetName(row, $"{Presentation.DisplayName(collector.Name)}, {caption}, {(open ? "expanded" : "collapsed")}");
        row.Click += (_, _) => Toggle(collector);
        return row;
    }

    /// What opens under a source: what's wrong now, its channels on the same axis, what went wrong recently, and the
    /// process facts with the log and data a click away.
    private StackPanel SourceDetail(CaptureStatus status, Collector collector, long now, long dayStart, long dayEnd, List<Lane> lanes)
    {
        var severity = Presentation.SeverityOf(collector);
        var detail = new StackPanel { Spacing = 14, Margin = new(Indent, 0, 0, 14) };

        // The row already says "Stopped", and a failed run is listed under Recent Issues with its time. Channels are only
        // known to be down while the source runs.
        var problems = collector.Problems.Zip(Presentation.ProblemSentences(collector, now))
            .Where(pair => pair.First is not ("run_failed" or "not_loaded"))
            .Select(pair => (Text: pair.Second, Severity: pair.First is "not_running" or "restarting" ? Severity.Failure : Severity.Warning))
            .Concat(severity == Severity.Ok ? lanes.Select(lane => lane.CurrentProblem).OfType<string>().Select(text => (Text: text, Severity: Severity.Warning)) : [])
            .ToList();
        if (problems.Count > 0)
        {
            var list = new StackPanel { Spacing = 6 };
            foreach (var problem in problems)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                line.Children.Add(new FontIcon { Glyph = Theme.Glyph(problem.Severity), FontSize = 14, Foreground = Theme.Of(problem.Severity) });
                line.Children.Add(Selectable(problem.Text, null));
                list.Children.Add(line);
            }
            detail.Children.Add(list);
        }

        if (lanes.Count > 0)
        {
            var channels = new StackPanel();
            var tint = new SolidColorBrush(((SolidColorBrush)Theme.Accent).Color) { Opacity = 0.5 };
            foreach (var lane in lanes)
            {
                var grid = new Grid { ColumnSpacing = 12 };
                grid.ColumnDefinitions.Add(new() { Width = new GridLength(LabelWidth - Indent) });
                grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                var name = new TextBlock
                {
                    Text = lane.Name, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = lane.CurrentProblem is not null && severity == Severity.Ok ? Theme.Caution : Theme.Secondary,
                };
                AutomationProperties.SetName(name, $"{lane.Name}, {lane.CurrentProblem ?? "Available"}");
                Place(grid, name, 0);
                var track = new Track(dayStart, dayEnd, coverageNow, lane.Marks, 6, tint);
                var id = lane.Id;
                updates.Add(() => { if (Lanes(collector).Find(item => item.Id == id) is { } current) track.Update(coverageNow, current.Marks); });
                Place(grid, track, 1);
                channels.Children.Add(grid);
            }
            detail.Children.Add(channels);
        }

        var issues = Presentation.RecentIssues(collector).Take(5).ToList();
        if (issues.Count > 0)
        {
            var block = new StackPanel { Spacing = 6 };
            block.Children.Add(new TextBlock { Text = "Recent Issues", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Theme.Secondary });
            var table = new Grid { ColumnSpacing = 12, RowSpacing = 5 };
            table.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            table.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            table.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            foreach (var (issue, index) in issues.Select((issue, index) => (issue, index)))
            {
                table.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var time = new TextBlock { Text = Presentation.TimeText(issue.AtUtcMs, now), FontSize = 13, Foreground = Theme.Secondary };
                ToolTipService.SetToolTip(time, Presentation.AbsoluteText(issue.AtUtcMs));
                Place(table, time, 0, index);
                Place(table, new TextBlock { Text = issue.Count > 1 ? $"{issue.Title} ×{issue.Count}" : issue.Title, FontSize = 13 }, 1, index);
                Place(table, Selectable(issue.Text, Theme.Secondary, size: 13), 2, index);
            }
            block.Children.Add(table);
            detail.Children.Add(block);
        }

        var facts = new Grid { ColumnSpacing = 14 };
        facts.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        facts.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        facts.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var diagnostics = Selectable(Presentation.Diagnostics(collector, now), Theme.Secondary, size: 12);
        diagnostics.VerticalAlignment = VerticalAlignment.Center;
        void Facts()
        {
            if (this.status?.Collectors.Find(item => item.Name == collector.Name) is not { } current) return;
            diagnostics.Text = Presentation.Diagnostics(current, this.status.GeneratedAtUtcMs);
            ToolTipService.SetToolTip(diagnostics, current.Version);
        }
        Facts();
        updates.Add(Facts);
        Place(facts, diagnostics, 0);
        // The supervisor creates both logs at start, so one of them is often empty; only those with output open.
        var store = status.Store;
        List<string> Logs() => [.. new[] { "err", "out" }.Select(kind => Path.Combine(store, "logs", $"{collector.Name}.{kind}.log"))
            .Where(log => new FileInfo(log) is { Exists: true, Length: > 0 })];
        var openLog = Link("Open Log", $"log:{collector.Name}", false, () => { foreach (var log in Logs()) Open(log); });
        var data = Path.Combine(store, "observations", collector.Name);
        var openData = Link("Open Data Folder", $"data:{collector.Name}", false, () => Open(data));
        void Files()
        {
            var logs = Logs();
            openLog.IsEnabled = logs.Count > 0;
            ToolTipService.SetToolTip(openLog, logs.Count > 0 ? string.Join(", ", logs.Select(Path.GetFileName)) : "No log output yet");
            openData.IsEnabled = Directory.Exists(data);
        }
        Files();
        updates.Add(Files);
        Place(facts, openLog, 1);
        Place(facts, openData, 2);
        detail.Children.Add(facts);
        return detail;
    }

    // Footer

    private static string Footer(CaptureStatus status) => string.Join(" · ", new[]
    {
        status.Instance, status.HostVersion is { } version ? $"Orisumi {Presentation.ShortVersion(version)}" : null, Presentation.CollectorVersionNote(status),
    }.OfType<string>());

    private Grid FooterRow(CaptureStatus status)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var text = Selectable(Footer(status), Theme.Secondary, size: 12);
        text.VerticalAlignment = VerticalAlignment.Center;
        Place(grid, text, 0);
        Place(grid, Link("Open Store Folder", "store", Directory.Exists(status.Store), () => Open(status.Store)), 1);
        return grid;
    }

    // Pieces

    private T Focusable<T>(T control, string tag) where T : Control
    {
        control.Tag = tag;
        focusable[tag] = control;
        return control;
    }

    private HyperlinkButton Link(string text, string tag, bool enabled, Action action)
    {
        var link = Focusable(new HyperlinkButton { Content = text, FontSize = 12, IsEnabled = enabled, Padding = new(4, 2, 4, 2) }, tag);
        link.Click += (_, _) => action();
        return link;
    }

    private static TextBlock Selectable(string text, Brush? foreground, bool center = false, double size = 14, int lines = 0)
    {
        var block = new TextBlock
        {
            Text = text, FontSize = size, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, MaxLines = lines,
            TextTrimming = lines > 0 ? TextTrimming.CharacterEllipsis : TextTrimming.None,
            TextAlignment = center ? TextAlignment.Center : TextAlignment.Left,
        };
        if (foreground is not null) block.Foreground = foreground;
        return block;
    }

    private static void Place(Grid grid, FrameworkElement element, int column, int row = 0)
    {
        Grid.SetColumn(element, column);
        Grid.SetRow(element, row);
        grid.Children.Add(element);
    }

    private async void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception error) { await Ask($"Can't open {Path.GetFileName(path)}", $"{error.Message}\n\n{path}", null, "OK"); }
    }

    /// A dialog; true when the primary button was chosen. Only one can be open.
    private async Task<bool> Ask(string title, string text, string? primary, string close)
    {
        if (dialogOpen || Content.XamlRoot is null) return false;
        dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = title, Content = Selectable(text, null), CloseButtonText = close, XamlRoot = Content.XamlRoot,
                DefaultButton = ContentDialogButton.Close,
            };
            if (primary is not null) dialog.PrimaryButtonText = primary;
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { dialogOpen = false; }
    }
}

/// Timers on the window's thread that stop with it.
internal sealed class DispatcherQueueTimerSet
{
    private readonly List<Microsoft.UI.Dispatching.DispatcherQueueTimer> timers = [];

    internal DispatcherQueueTimerSet(Microsoft.UI.Dispatching.DispatcherQueue queue, params (Func<TimeSpan> Interval, Action Tick)[] ticks)
    {
        foreach (var (interval, tick) in ticks)
        {
            var timer = queue.CreateTimer();
            timer.Interval = interval();
            timer.Tick += (_, _) => { timer.Interval = interval(); tick(); };
            timer.Start();
            timers.Add(timer);
        }
    }

    internal void Stop() { foreach (var timer in timers) timer.Stop(); }
}
