using System.Diagnostics.CodeAnalysis;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Orisumi.App;

namespace Orisumi.Gui;

/// Midnight-to-midnight lane: what ran in the solid tint, gaps in the caution colour, failures as red ticks.
/// The part of the day that hasn't happened yet stays empty.
internal sealed partial class Track : Canvas
{
    private readonly long start, end;
    private long now;
    private IReadOnlyList<Mark> marks;
    private readonly double bar;
    private readonly Brush tint;

    internal Track(long start, long end, long now, IReadOnlyList<Mark> marks, double bar, Brush tint)
    {
        (this.start, this.end, this.now, this.marks, this.bar, this.tint) = (start, end, now, marks, bar, tint);
        Height = bar + 10;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Center;
        SizeChanged += (_, _) => Draw();
    }

    /// Redraws only when something moved, so a tooltip that is open stays open.
    internal void Update(long now, IReadOnlyList<Mark> marks)
    {
        if (now == this.now && marks.SequenceEqual(this.marks)) return;
        (this.now, this.marks) = (now, marks);
        Draw();
    }

    private void Draw()
    {
        Children.Clear();
        var width = ActualWidth;
        if (width <= 0) return;
        double X(long time) => (time - start) / (double)(end - start) * width;
        var middle = Height / 2;

        for (var quarter = 1; quarter < 4; quarter++)
            Add(new Rectangle { Width = 1, Height = Height, Fill = Theme.Brush("DividerStrokeColorDefaultBrush") }, Timeline.TickFraction(quarter * 6, start, end) * width, 0);
        Add(Capsule(Math.Max(0, X(now)), bar, Theme.Brush("ControlStrongFillColorDisabledBrush"), 0.35), 0, middle - bar / 2);

        foreach (var mark in marks.OrderBy(mark => mark.Kind))
        {
            var left = X(mark.Start);
            var span = X(mark.End) - left;
            var fill = mark.Kind switch { MarkKind.On => tint, MarkKind.Warning => Theme.Caution, _ => Theme.Critical };
            Rectangle shape;
            if (mark.Kind == MarkKind.On || span >= 3)
                shape = Add(Capsule(Math.Max(bar / 2, span), bar, fill), left, middle - bar / 2);
            else
                // An instant: a tick taller than the bar, so it shows against any background.
                shape = Add(Capsule(2.5, bar + 6, fill), left - 1.25, middle - (bar + 6) / 2);
            ToolTipService.SetToolTip(shape, mark.Help);
        }

        var line = Add(new Rectangle { Width = 1.5, Height = Height, Fill = Theme.Brush("TextFillColorSecondaryBrush") }, X(now) - 0.75, 0);
        ToolTipService.SetToolTip(line, $"Now · {Presentation.ClockText(now)}");
    }

    private static Rectangle Capsule(double width, double height, Brush fill, double opacity = 1) =>
        new() { Width = width, Height = height, RadiusX = height / 2, RadiusY = height / 2, Fill = fill, Opacity = opacity };

    private Rectangle Add(Rectangle shape, double left, double top)
    {
        SetLeft(shape, left);
        SetTop(shape, top);
        Children.Add(shape);
        return shape;
    }
}

/// The hours under the lanes: midnight at the edge, the others centred on their quarter line.
internal sealed partial class HourAxis : Canvas
{
    private readonly long start, end;

    internal HourAxis(long start, long end)
    {
        (this.start, this.end) = (start, end);
        Height = 16;
        SizeChanged += (_, _) => Draw();
    }

    private void Draw()
    {
        Children.Clear();
        foreach (var hour in new[] { 0, 6, 12, 18 })
        {
            var label = new TextBlock { Text = $"{hour:00}:00", FontSize = 11, Foreground = Theme.Brush("TextFillColorSecondaryBrush") };
            label.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            SetLeft(label, Timeline.TickFraction(hour, start, end) * ActualWidth - (hour == 0 ? 0 : label.DesiredSize.Width / 2));
            Children.Add(label);
        }
    }
}

/// Theme resources by key. WinUI hands back resources, and the presenter, as plain WinRT objects that CsWinRT finds a
/// .NET type for by name; NativeAOT keeps no names for types that are only ever cast to, so they come back as a bare
/// DependencyObject and the cast fails. These attributes keep the names of the types the window casts to.
internal static class Theme
{
    private const DynamicallyAccessedMemberTypes Constructors =
        DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors;

    [DynamicDependency(Constructors, typeof(Style))]
    [DynamicDependency(Constructors, typeof(SolidColorBrush))]
    [DynamicDependency(Constructors, typeof(OverlappedPresenter))]
    internal static void KeepTypes() { }

    internal static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    internal static Brush Caution => Brush("SystemFillColorCautionBrush");
    internal static Brush Critical => Brush("SystemFillColorCriticalBrush");
    internal static Brush Secondary => Brush("TextFillColorSecondaryBrush");
    internal static Brush Tertiary => Brush("TextFillColorTertiaryBrush");
    internal static Brush Accent => Brush("AccentFillColorDefaultBrush");

    internal static Brush Of(Severity severity) => severity switch
    {
        Severity.Ok => Brush("SystemFillColorSuccessBrush"),
        Severity.Stopped => Tertiary,
        Severity.Warning => Caution,
        _ => Critical,
    };

    /// Segoe Fluent Icons: completed, pause, warning, error.
    internal static string Glyph(Severity severity) => severity switch
    {
        Severity.Ok => "",
        Severity.Stopped => "",
        Severity.Warning => "",
        _ => "",
    };

    internal static Style Style(string key) => (Style)Application.Current.Resources[key];
}
