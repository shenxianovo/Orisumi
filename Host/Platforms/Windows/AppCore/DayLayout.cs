using System.Drawing;

namespace Orisumi.App;

/// Where everything stands on the day's floor: one row per source on one time axis, and under the opened one its
/// channels. DayLayout.swift is the same for the macOS window. It draws nothing, so it can be checked anywhere.
internal sealed class DayLayout
{
    /// `Track` is the top of a row's belt, `Tall` its height.
    internal sealed record Row(Source Source, float Top, float Box, float Tall, bool Opened) { internal float Track => Top + Box - Tall; }
    internal sealed record Lane(SourceChannel Channel, float Top);
    internal sealed record Tip(RectangleF Area, string Title, string More);

    internal const float LaneTall = 9;
    /// Room under the rows for the hours.
    internal const float Foot = 30;
    private const int LaneLimit = 13;

    private readonly Shell shell;
    internal SizeF Size { get; }
    internal Day Day { get; }
    internal long Now { get; }
    internal List<Row> Rows { get; } = [];
    internal List<Lane> Lanes { get; } = [];
    internal float LaneStep { get; }

    internal DayLayout(Today today, Shell shell, Look look, SizeF size, string? open)
    {
        (this.shell, Size, Day, Now) = (shell, size, today.Day, today.GeneratedAtUtcMs);
        var all = today.Collectors.OrderBy(source => look.Order(source.Name)).ToList();
        var room = size.Height - Foot;
        var picked = all.Find(source => source.Name == open);
        var shown = picked?.Channels.Take(LaneLimit).ToList() ?? [];
        LaneStep = shown.Count > 9 ? 17 : 21;
        var under = shown.Count * LaneStep;
        // Opened: its own row of 74, its channels, and the others in what is left.
        var step = picked is null ? Math.Min(66, room / Math.Max(1, all.Count)) : Math.Min(35, (room - 86 - under) / Math.Max(1, all.Count - 1));
        var y = 0f;
        foreach (var source in picked is null ? all : [picked, .. all.Where(source => source != picked)])
        {
            var mine = source == picked;
            var row = new Row(source, y, mine ? 74 : step, mine ? 42 : picked is null ? Math.Min(44, step - 17) : Math.Min(20, step - 8), mine);
            Rows.Add(row);
            y += row.Box;
            if (!mine) continue;
            Lanes.AddRange(shown.Select((channel, index) => new Lane(channel, y + 14 + index * LaneStep)));
            y += under + 12;
        }
    }

    internal float X(long time) => (float)((double)(time - Day.Start) / (Day.End - Day.Start) * Size.Width);

    internal (float Left, float Width) Run(long[] run) => (X(run[0]), Math.Max(1.5f, X(run[1]) - X(run[0]) - 0.7f));

    /// The stretch since a source stopped.
    internal (float Left, float Width)? Gone(Source source) =>
        source.StoppedUtcMs is { } stopped ? (X(stopped) + 1.5f, Math.Max(4, X(Now) - X(stopped) - 1.5f)) : null;

    /// Where a row's name goes, `wide` by itself and `all` with what follows it: on the longest box, or else on the open
    /// belt after the last one or before the first.
    internal (float X, bool OnBox) Name(Source source, float wide, float all)
    {
        if (source.Runs.Length == 0) return (13, false);
        var longest = Run(source.Runs.MaxBy(run => run[1] - run[0])!);
        if (longest.Width > wide + 36) return (longest.Left + 13, true);
        var after = X(source.Runs[^1][1]) + 22;
        return after + all + 6 > Size.Width && X(source.Runs[0][0]) > all + 28 ? (13, false) : (Math.Min(after, Size.Width - all - 6), false);
    }

    /// The row a point is on, its box's top face included.
    internal Row? RowAt(PointF point) =>
        Rows.Find(row => point.X >= 0 && point.X <= Size.Width && point.Y >= row.Track - 8 && point.Y <= row.Track + row.Tall);

    internal Tip? TipAt(PointF point)
    {
        if (RowAt(point) is { } row)
        {
            foreach (var run in row.Source.Runs.Reverse())
            {
                var (left, width) = Run(run);
                if (point.X >= left - 1 && point.X <= left + width + 1)
                    return new(new(left, row.Track, width, row.Tall), Range(run[0], run[1]), shell.SpanText(run[1] - run[0]));
            }
            return Gone(row.Source) is var (from, wide) && point.X >= from && point.X <= from + wide
                ? new(new(from, row.Track, wide, row.Tall), Range(row.Source.StoppedUtcMs!.Value, Now), shell.Doing(row.Source)) : null;
        }
        if (Lanes.Find(lane => point.Y >= lane.Top - 3 && point.Y <= lane.Top + LaneTall + 3) is not { } on) return null;
        Tip Told(long start, long end, string more) =>
            new(new(X(start), on.Top, Math.Max(3, X(end) - X(start)), LaneTall), $"{shell.Channel(on.Channel)}　{Range(start, end)}", more);
        // A gap can be a pixel wide on top of what it interrupts; it answers first and a little further out.
        if (on.Channel.Off.Find(gap => point.X >= X(gap.Start) - 2 && point.X <= X(gap.End) + 2) is { } off)
            return Told(off.Start, off.End, shell.Detail(off.Reason) ?? shell.Code("unavailable"));
        return Array.Find(on.Channel.On, run => point.X >= X(run[0]) && point.X <= X(run[1])) is { } reading
            ? Told(reading[0], reading[1], shell.SpanText(reading[1] - reading[0])) : null;
    }

    private string Range(long start, long end) => $"{Shell.Clock(start)} – {(end >= Now ? shell.Say("now") : Shell.Clock(end))}";
}
