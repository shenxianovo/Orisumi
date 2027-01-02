using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Numerics;
using Orisumi.App;

namespace Orisumi.Gui;

/// What the window shows: on the left what is going on and what to do about it, on the right the day so far as boxes on
/// a floor, one row per source. A row opens into its channels. While something is left to set up, the left side asks for it
/// and the floor shows what is connected. DayView.swift draws the same for the macOS window.
internal sealed class DayPage(Painter painter, Shell shell, Look look)
{
    /// Something to press. `Key` tells it from the others across frames.
    private sealed record Zone(string Key, RectangleF Area, Action Do);

    private const float Left = 32, LeftWidth = 206, Lead = 274, Top = 56, Trail = 30, Bottom = 26, NoteIndent = 42;
    private const double Reveal = 0.7, Move = 0.34;

    private readonly List<Zone> zones = [];
    private readonly Stopwatch since = Stopwatch.StartNew();
    private Dictionary<string, (float Track, float Tall, float Strength)> drawn = [], before = [];
    private DayLayout? layout;
    private double? revealed, moved;
    private string? open, over, pressed, focus;
    private PointF? pointer;
    private Look.Side side = look.Dark;
    private Guide? guide;
    private bool mayInstall;

    internal required Action Start { get; init; }
    internal required Action Stop { get; init; }
    internal required Action Refresh { get; init; }
    internal required Action<string> Show { get; init; }
    internal required Action Install { get; init; }
    internal required Action Later { get; init; }

    /// Fixed by the person's settings: no movement.
    internal bool Still { get; set; }
    /// Whether the picture is moving, so another frame has to follow.
    internal bool Moving { get; private set; }

    // Input. Each returns whether something looks different now.

    internal bool PointAt(PointF? point)
    {
        var tip = Tip();
        pointer = point;
        var now = At(point);
        if (now == over && Tip() == tip) return false;
        over = now;
        return true;
    }

    internal bool Press(PointF point)
    {
        (pressed, focus) = (At(point), null);
        return true;
    }

    internal bool Release(PointF point)
    {
        var key = pressed;
        pressed = null;
        if (key is not null && key == At(point)) zones.Find(zone => zone.Key == key)?.Do();
        return true;
    }

    /// Tab and the arrows move, Enter and Space press, Escape goes back to all sources.
    internal bool Key(ConsoleKey key, bool shift)
    {
        switch (key)
        {
            case ConsoleKey.Escape when open is not null: Pick(null); return true;
            case ConsoleKey.Tab when zones.Count > 0: Step(zones, shift ? -1 : 1); return true;
            case ConsoleKey.UpArrow or ConsoleKey.DownArrow when zones.Exists(IsRow): Step(zones.FindAll(IsRow), key == ConsoleKey.UpArrow ? -1 : 1); return true;
            case ConsoleKey.Enter or ConsoleKey.Spacebar when zones.Find(zone => zone.Key == focus) is { } zone: zone.Do(); return true;
            default: return false;
        }

        static bool IsRow(Zone zone) => zone.Key.StartsWith("row:", StringComparison.Ordinal);
        void Step(List<Zone> among, int by)
        {
            var at = among.FindIndex(zone => zone.Key == focus);
            focus = among[at < 0 ? by > 0 ? 0 : among.Count - 1 : (at + by + among.Count) % among.Count].Key;
        }
    }

    private string? At(PointF? point) => point is { } at ? zones.Find(zone => zone.Area.Contains(at))?.Key : null;

    private DayLayout.Tip? Tip() => guide is null && pointer is { } at ? layout?.TipAt(new(at.X - Lead, at.Y - Top)) : null;

    private void Pick(string? source)
    {
        open = source == open ? null : source;
        (before, moved) = (drawn, since.Elapsed.TotalSeconds);
    }

    // The picture

    internal void Draw(SizeF size, Today? day, string? error, string where, bool busy, bool dark, Guide? guide, bool declined, bool mayInstall)
    {
        (this.guide, this.mayInstall) = (guide, mayInstall);
        side = dark ? look.Dark : look.Light;
        zones.Clear();
        layout = null;
        Moving = false;
        Floor(size);
        if (error is not null) Message(shell.Say("unreadable"), [error, where]);
        else if (day is null) Message(shell.Say("reading"), []);
        else if (day.Collectors.Count == 0) Message(shell.Sentence(day), []);
        else
        {
            if (guide is not null || day.Collectors.TrueForAll(source => source.Name != open)) open = null;
            Day(size, day, busy, declined);
        }
        // What the pointer rests on can be another thing in this frame than in the last one.
        over = At(pointer);
        if (zones.Find(zone => zone.Key == focus) is { } focused) painter.Frame(RectangleF.Inflate(focused.Area, 3, 3), side.Ink, 2);
    }

    /// From 0 to 1 over a time, fast at first; the frame after this one has to follow until it is there.
    private float Progress(double? from, double length)
    {
        var share = Still || from is null ? 1 : Math.Clamp((since.Elapsed.TotalSeconds - from.Value) / length, 0, 1);
        if (share < 1) Moving = true;
        return 1 - MathF.Pow(1 - (float)share, 4);
    }

    private static float Between(float from, float to, float share) => from + (to - from) * share;

    private void Floor(SizeF size)
    {
        painter.Slope(size, side.Near, side.Far, new(size.Width * 0.32f, 0), new(size.Width * 0.68f, size.Height), 0.7f);
        for (var y = 11f; y < size.Height; y += 22)
            for (var x = 11f; x < size.Width; x += 22) painter.Fill(x - 0.75f, y - 0.75f, 1.5f, 1.5f, side.Speck);
    }

    private void Message(string title, string[] lines)
    {
        painter.Write(title, Left, 56, 26, side.Ink, Painter.Wide);
        var y = 78f;
        foreach (var line in lines) y += painter.Paragraph(line, Left, y, 13, side.Muted, 560) + 12;
        if (lines.Length > 0) Button("retry", shell.Say("retry"), Left, y + 4, first: true, Refresh);
    }

    private void Day(SizeF size, Today day, bool busy, bool declined)
    {
        revealed ??= since.Elapsed.TotalSeconds;
        var room = new SizeF(size.Width - Lead - Trail, size.Height - Top - Bottom);
        layout = new(guide?.Board(day) ?? day, shell, look, room, open);
        var picked = layout.Rows[0].Opened ? layout.Rows[0].Source : null;
        var share = Progress(moved, Move);

        painter.Origin = new(-20 * (1 - share), 0);
        painter.Strength = share;
        if (guide is not null) SetUp(guide, busy, declined); else if (picked is null) Overview(day); else Detail(picked, size.Height - Bottom - 70);
        (painter.Origin, painter.Strength) = (default, 1);
        Footer(day, picked, size.Height, busy);

        painter.Origin = new(Lead, Top);
        if (guide is null) Hours(room);
        // The opened row last: it passes over the others on its way up.
        drawn = [];
        foreach (var row in layout.Rows.OrderBy(row => row.Opened))
        {
            var key = "row:" + row.Source.Name;
            var strength = open is null || row.Opened ? 1 : over == key ? 0.75f : 0.3f;
            var (track, tall) = (row.Track, row.Tall);
            if (share < 1 && before.TryGetValue(row.Source.Name, out var was))
                (track, tall, strength) = (Between(was.Track, track, share), Between(was.Tall, tall, share), Between(was.Strength, strength, share));
            drawn[row.Source.Name] = (track, tall, strength);
            Boxes(row, track, tall, strength, Progress(revealed, Reveal));
        }
        if (guide is not null)
        {
            if (guide.Next == Guide.Step.Browser && layout.Rows.Find(row => row.Source.Name == "browser") is { } about)
                Corners(new(-9, about.Track - 18, room.Width + 18, about.Tall + 26));
            painter.Origin = default;
            return;
        }
        foreach (var row in layout.Rows)
            zones.Add(new("row:" + row.Source.Name, new(Lead, Top + row.Track - 8, room.Width, row.Tall + 8), () => Pick(row.Source.Name)));
        if (picked is not null)
        {
            painter.Strength = share;
            Corners(new(-9, layout.Rows[0].Track - 18, room.Width + 18, layout.Rows[0].Tall + 26));
            painter.Strength = Still || moved is null ? 1 : (float)Math.Clamp((since.Elapsed.TotalSeconds - moved.Value - 0.16) / 0.26, 0, 1);
            if (painter.Strength < 1) Moving = true;
            Lanes(look.Of(picked.Name), room.Width);
            painter.Strength = 1;
        }
        Present(room);
        if (!Moving && Tip() is { } tip) Label(tip, size);
        painter.Origin = default;
    }

    // The left side

    /// The one thing to do next.
    private void SetUp(Guide guide, bool busy, bool declined)
    {
        var wide = painter.Write($"{guide.Number}", Left - 3, 88, 76, side.Ink, Painter.Wide);
        painter.Write($"/{guide.Count}", Left + 1 + wide, 88, 26, side.Muted, Painter.Wide);
        var starting = guide.Next != Guide.Step.Browser;
        var (title, note) = starting ? ("guide_start", "guide_start_note") : guide.Elsewhere ? ("guide_elsewhere", "guide_elsewhere_note") : ("guide_browser", "guide_browser_note");
        var y = 104f;
        y += painter.Paragraph(shell.Say(title), Left, y, 20, side.Ink, LeftWidth, 700) + 10;
        y += painter.Paragraph(shell.Say(note), Left, y, 13, side.Muted, LeftWidth) + 10;
        if (starting) y += painter.Paragraph(shell.Say(declined ? "guide_declined" : "guide_admin"), Left, y, 13, declined ? side.Ink : side.Muted, LeftWidth) + 10;
        y += 8;
        if (starting) Button("start", shell.Say(busy ? "starting" : "start"), Left, y, first: true, busy ? null : Start, shield: true);
        else
        {
            var words = shell.Say("guide_install");
            Button("install", words, Left, y, first: true, Install);
            var later = shell.Say("guide_later");
            var area = new RectangleF(Left + painter.Width(words, 13, Painter.Bold) + 32, y + 3, painter.Width(later, 13) + 12, 22);
            zones.Add(new("later", area, Later));
            if (over == "later") painter.Fill(area, side.Ink);
            painter.Write(later, area.X + 6, y + 18.5f, 13, over == "later" ? side.Paper : side.Muted);
        }
    }

    private void Overview(Today day)
    {
        var good = day.Collectors.Count(source => source.Health == Health.Ok).ToString(CultureInfo.InvariantCulture);
        var wide = painter.Write(good, Left - 3, 88, 76, side.Ink, Painter.Wide);
        painter.Write($"/{day.Collectors.Count}", Left + 1 + wide, 88, 26, side.Muted, Painter.Wide);
        painter.Write(shell.Sentence(day), Left, 122, 17, side.Ink, 700, LeftWidth);

        Figure(0, 0, shell.Say("recorded"), shell.Span(day.RecordedMs));
        Figure(1, 0, shell.Say("failures"), (Number(day.ReadFailures), shell.Say("times")));
        Figure(0, 1, shell.Say("breaks", shell.Source("windows")), (Number(day.Breaks), shell.Say("times")));
        Figure(1, 1, shell.Say("broken"), shell.Span(day.BrokenMs));

        var wrong = layout!.Rows.Select(row => row.Source).Where(source => source.Health == Health.Attention).Take(3).ToList();
        var y = 288f;
        foreach (var source in wrong)
        {
            Note(source.DownSince ?? source.StoppedUtcMs ?? source.SinceUtcMs, shell.Source(source.Name), y);
            Plate(shell.Doing(source), Left + NoteIndent, y + 19, 12, side.Ink, side.Paper, Lead - Left - NoteIndent - 12);
            y += 46;
        }
        if (wrong.Count > 0 && day.Issues.Count > 0)
        {
            painter.Write(shell.Say("earlier"), Left, y + 8, 12, side.Muted);
            y += 32;
        }
        Issues(day.Issues.Take(wrong.Count == 0 ? 3 : 4 - wrong.Count), issue => shell.Source(issue.Source ?? ""), y);
    }

    private static string Number(int count) => count.ToString("#,0", CultureInfo.InvariantCulture);

    private void Figure(int column, int row, string name, (string Number, string Unit) value)
    {
        float x = Left + column * 108, y = 164 + row * 57;
        painter.Write(name, x, y, 12, side.Muted, room: 98);
        var wide = painter.Write(value.Number, x, y + 25, 23, side.Ink, Painter.Wide);
        painter.Write(value.Unit, x + wide + 3, y + 25, 12, side.Muted);
    }

    /// When, and what it is about; what happened goes under it.
    private void Note(long? time, string title, float y)
    {
        if (time is { } at) painter.Write(Shell.Clock(at), Left, y, 12, side.Muted);
        painter.Write(title, Left + NoteIndent, y, 12, side.Ink, Painter.Bold, LeftWidth - NoteIndent);
    }

    private void Issues(IEnumerable<Issue> issues, Func<Issue, string> about, float y)
    {
        foreach (var issue in issues)
        {
            var name = about(issue);
            var what = (shell.Detail(issue.Detail) ?? shell.Code(issue.Code)) + (issue.Count > 1 ? $" ×{issue.Count}" : "");
            Note(issue.AtUtcMs, name.Length == 0 ? what : name, y);
            if (name.Length > 0) painter.Write(what, Left + NoteIndent, y + 17, 12, side.Muted, room: LeftWidth - NoteIndent);
            y += name.Length == 0 ? 25 : 42;
        }
    }

    private void Detail(Source source, float end)
    {
        var back = $"‹ {shell.Say("all_sources")}";
        var area = new RectangleF(Left - 6, 16, painter.Width(back, 13) + 12, 22);
        zones.Add(new("back", area, () => Pick(null)));
        if (over == "back") painter.Fill(area, side.Ink);
        painter.Write(back, Left, 31.5f, 13, over == "back" ? side.Paper : side.Muted);

        var title = shell.Source(source.Name);
        var size = title.Length > 9 ? 24f : 32f;
        size *= Math.Clamp((LeftWidth - 23) / painter.Width(title, size, Painter.Wide), 0.6f, 1);
        var swatch = new RectangleF(Left, 55, 14, 14);
        painter.Fill(swatch, look.Of(source.Name));
        painter.Frame(swatch, side.Edge);
        painter.Write(title, Left + 23, 62 + size * 0.35f, size, side.Ink, Painter.Wide, LeftWidth - 23);

        var doing = shell.Doing(source);
        var when = shell.Say("since", Shell.Clock(source.DownSince ?? source.SinceUtcMs ?? source.StoppedUtcMs ?? 0));
        var wide = source.Health == Health.Attention ? Plate(doing, Left, 100, 13, side.Ink, side.Paper, LeftWidth) : painter.Write(doing, Left, 100, 13, side.Ink, Painter.Bold, LeftWidth);
        var beside = wide + 6 + painter.Width(when, 13) <= LeftWidth;
        painter.Write(when, beside ? Left + wide + 6 : Left, beside ? 100 : 122, 13, side.Muted);

        foreach (var lane in layout!.Lanes)
        {
            var y = Top + lane.Top + DayLayout.LaneTall / 2 + 4.2f;
            var taken = 0f;
            if (lane.Channel.Down is { } down)
            {
                var words = shell.Detail(down) ?? shell.Code("unavailable");
                taken = painter.Width(words, 11, Painter.Bold) + 10;
                Plate(words, Left + LeftWidth - taken, y, 11, side.Ink, side.Paper);
            }
            else if (lane.Channel.On.Length == 0)
            {
                var words = shell.Say("reads", Number(lane.Channel.ReadCount));
                taken = painter.Width(words, 12);
                painter.Write(words, Left + LeftWidth - taken, y, 12, side.Ink);
            }
            painter.Write(shell.Channel(lane.Channel), Left, y, 12, lane.Channel.Down is null ? side.Muted : side.Ink, room: LeftWidth - taken - 4);
        }
        // Under the channels, as many as there is room for above the buttons.
        var top = Top + (layout.Lanes.Count > 0 ? layout.Lanes[^1].Top + layout.LaneStep + 12 : 88);
        Issues(source.Issues.Take(Math.Clamp((int)((end - top) / 42), 0, 3)), issue => issue.Scope is null ? "" : shell.Channel(issue.Scope), top + 11);
    }

    private void Footer(Today day, Source? picked, float height, bool busy)
    {
        float x = Left, y = height - 79;
        void Next(string key, bool first, Action? act)
        {
            var words = shell.Say(key);
            Button(key, words, x, y, first, busy ? null : act);
            x += painter.Width(words, 13, Painter.Bold) + 32;
        }
        if (guide is not null) { }
        else if (picked is null)
        {
            if (day.Health != Health.Ok) Next(day.Loaded ? "restart" : "start", first: true, Start);
            if (day.Loaded) Next("stop", first: false, Stop);
        }
        else
        {
            // Both logs exist from the first start, so one of them is often empty; only those with output open.
            var logs = new[] { "err", "out" }.Select(kind => new FileInfo(Path.Combine(day.Store, "logs", $"{picked.Name}.{kind}.log")))
                .Where(file => file is { Exists: true, Length: > 0 }).Select(file => file.FullName).ToList();
            var data = Path.Combine(day.Store, "facts", picked.Name);
            Next("log", first: false, logs.Count > 0 ? () => logs.ForEach(Show) : null);
            if (mayInstall && picked.Name == "browser" && (!picked.Seen || day.Extension is { Refused: true })) Next("guide_install", first: true, Install);
            else Next("data", first: false, Directory.Exists(data) ? () => Show(data) : null);
        }
        painter.Write(day.Version, Left, height - 30, 11, side.Muted, room: LeftWidth);
    }

    /// A `shield` is Windows' mark for what it will ask about.
    private void Button(string key, string words, float x, float y, bool first, Action? act, bool shield = false)
    {
        var before = shield ? 17 : 0;
        var area = new RectangleF(x, y, painter.Width(words, 13, Painter.Bold) + 24 + before, 28);
        if (act is not null) zones.Add(new(key, area, act));
        bool lit = act is not null && over == key, full = first || lit;
        var ground = first && lit ? look.Now : side.Ink;
        painter.Strength = act is null ? 0.4f : pressed == key ? 0.7f : 1;
        if (full) painter.Fill(area, ground);
        else painter.Frame(area, side.Edge);
        if (shield)
        {
            float middle = x + 17, top = y + 8;
            painter.Shape(look.Of("windows"), new(middle, top), new(middle, top + 12), new(middle - 4, top + 8), new(middle - 5, top + 2));
            painter.Shape(look.Now.Mixed(Paint.Shade, 0.15f), new(middle, top), new(middle + 5, top + 2), new(middle + 4, top + 8), new(middle, top + 12));
        }
        painter.Write(words, x + 12 + before, y + 18.5f, 13, first && lit ? look.InkOnPaint : full ? side.Paper : side.Ink, Painter.Bold);
        painter.Strength = 1;
    }

    /// Words on a filled plate: what is wrong, never decoration.
    private float Plate(string words, float x, float baseline, float size, Paint ground, Paint ink, float room = 0)
    {
        float edge = size < 13 ? 5 : 8, tall = size * 1.5f;
        var wide = painter.Width(words, size, Painter.Bold) + 2 * edge;
        if (room > 0) wide = Math.Min(wide, room);
        painter.Fill(x, baseline - size * 0.35f - tall / 2, wide, tall, ground);
        painter.Write(words, x + edge, baseline, size, ink, Painter.Bold, wide - 2 * edge + 0.5f);
        return wide;
    }

    // The floor and what stands on it

    private void Hours(SizeF room)
    {
        for (var index = 0; index < layout!.Day.Hours.Length; index++)
        {
            var x = layout.X(layout.Day.Hours[index]);
            painter.Fill(Math.Min(x, room.Width - 1), 0, 1, room.Height - 22, side.Line.Faded(0.5f));
            var words = $"{index * 3:00}";
            var wide = painter.Width(words, 12, Painter.Wide);
            painter.Write(words, index == 0 ? x : index == layout.Day.Hours.Length - 1 ? x - wide : x - wide / 2, room.Height - 3, 12, side.Muted, Painter.Wide);
        }
    }

    /// A source's day on its belt: a box for each stretch it captured, seen from the front with its top and right side
    /// showing, hatching where it broke off, and its name on the longest box. A box ends, side and all, where its stretch
    /// ends, so gaps stay open and nothing reaches past the present.
    private void Boxes(DayLayout.Row row, float y, float tall, float strength, float shown)
    {
        var width = layout!.Size.Width;
        painter.Fill(0, y, width, tall, side.Belt);
        painter.Fill(0, y + tall, width, 1, side.Line);
        void Draw()
        {
            painter.Strength = strength;
            Stand(row.Source, y, tall);
            painter.Strength = 1;
            Name(row, y, tall, strength);
        }
        // Below 1 the day still runs in.
        if (shown < 1) painter.Clip(new(-20, y - 20, (width + 40) * shown, tall + 40), Draw);
        else Draw();
    }

    private void Stand(Source source, float y, float tall)
    {
        var paint = look.Of(source.Name);
        float deep = 9 + 8 * Math.Clamp((tall - 20) / 15, 0, 1), up = deep * 0.5f;
        Paint top = paint.Mixed(Paint.White, 0.24f), end = paint.Mixed(Paint.Shade, 0.3f), dark = Paint.Black.Faded(0.13f), light = Paint.White.Faded(0.1f);
        foreach (var run in source.Runs)
        {
            var (x, wide) = layout!.Run(run);
            float right = x + wide, into = Math.Min(deep * 0.62f, wide * 0.45f), front = right - into;
            painter.Shape(top, new(x, y), new(x + into, y - up), new(right, y - up), new(front, y));
            painter.Shape(end, new(front, y), new(right, y - up), new(right, y + tall - up), new(front, y + tall));
            painter.Fill(x, y, front - x, tall, paint);
            for (var rib = x + 8; rib < front - 1; rib += 10) painter.Rib(rib, y, tall, dark, light);
            if (front - x > 5) foreach (var edge in new[] { x, front - 2 }) painter.Fill(edge, y, 2, tall, dark);
        }
        if (source.DownSince is { } since)
        {
            // The source runs, one of its channels doesn't: a hatched foot since then.
            var foot = new RectangleF(layout!.X(since), y + tall * 0.8f, Math.Max(4, layout.X(layout.Now) - layout.X(since)), tall * 0.2f);
            painter.Fill(foot, side.Paper);
            painter.Hatch(foot, side.Ink, 7);
        }
        if (layout!.Gone(source) is var (from, gone))
        {
            var (area, wrong) = (new RectangleF(from, y, gone, tall), source.Health == Health.Attention);
            if (wrong) painter.Hatch(area, side.Ink, 8.5f);
            painter.Frame(area, wrong ? side.Ink : side.Muted, dashed: !wrong);
        }
    }

    /// The name, and right after it what is wrong: words beside the name don't pass for a time of the day. The opened
    /// source says it under its title.
    private void Name(DayLayout.Row row, float y, float tall, float strength)
    {
        var source = row.Source;
        // Sizes in between show for a moment while a row opens; whole ones look the same and stay few.
        float size = MathF.Round(13 + 12 * Math.Clamp((tall - 20) / 22, 0, 1)), middle = y + tall / 2;
        var (name, words) = (shell.Source(source.Name), source.Health == Health.Attention && !row.Opened ? shell.Doing(source) : null);
        var wide = painter.Width(name, size, Painter.Wide);
        var all = wide + (words is null ? 0 : painter.Width(words, 12, Painter.Bold) + 24);
        var (x, onBox) = layout!.Name(source, wide, all);
        var ink = !onBox || strength < 0.6f ? side.Ink : look.Of(source.Name).Bright ? look.InkOnPaint : Paint.White;
        // Lines through a name make it hard to read.
        if (!onBox && source.Health == Health.Attention && layout.Gone(source) is var (from, _) && x + wide > from)
            painter.Fill(x - 6, middle - size * 0.7f, wide + 12, size * 1.4f, side.Paper);
        painter.Write(name, x, middle + size * 0.35f, size, ink, Painter.Wide);
        // At the right edge it is cut short; what is beside the day says it in full.
        if (words is not null)
            Plate(words, x + wide + 12, middle + 12 * 0.35f, 12, ink, ink.Bright ? look.InkOnPaint : Paint.White, Math.Max(40, layout.Size.Width - x - wide - 18));
    }

    /// The opened source's channels: when each could be read, each read as a tick, hatched where it couldn't.
    private void Lanes(Paint paint, float width)
    {
        var color = paint.Mixed(side.Ink, 0.18f);
        foreach (var (channel, top) in layout!.Lanes)
        {
            painter.Fill(0, top, width, DayLayout.LaneTall, side.Belt);
            foreach (var run in channel.On)
            {
                var (x, wide) = layout.Run(run);
                painter.Fill(x, top, wide, DayLayout.LaneTall, color);
            }
            if (channel.On.Length == 0) foreach (var read in channel.Reads) painter.Fill(layout.X(read), top, 1, DayLayout.LaneTall, color.Faded(0.8f));
            foreach (var gap in channel.Off)
            {
                var area = new RectangleF(layout.X(gap.Start), top, Math.Max(2, layout.X(gap.End) - layout.X(gap.Start)), DayLayout.LaneTall);
                painter.Fill(area, area.Width < 5 ? side.Ink : side.Paper);
                if (area.Width < 5) continue;
                painter.Hatch(area, side.Ink, 7);
                painter.Frame(area, side.Ink);
            }
        }
    }

    /// The present: a yellow line with the time on top.
    private void Present(SizeF room)
    {
        var x = layout!.X(layout.Now);
        var words = Shell.Clock(layout.Now);
        var wide = painter.Width(words, 13, Painter.Wide) + 12;
        painter.Fill(x - 1, -20, 2, room.Height - 2, look.Now);
        painter.Fill(x - wide / 2, -22, wide, 18, look.Now);
        painter.Write(words, x - wide / 2 + 6, -8.5f, 13, look.InkOnPaint, Painter.Wide);
    }

    /// Four corners around what is chosen or pointed at.
    private void Corners(RectangleF area)
    {
        foreach (var x in new[] { area.X, area.Right - 12 })
            foreach (var y in new[] { area.Y, area.Bottom - 2 }) painter.Fill(x, y, 12, 2, side.Ink);
        foreach (var x in new[] { area.X, area.Right - 2 })
            foreach (var y in new[] { area.Y, area.Bottom - 12 }) painter.Fill(x, y, 2, 12, side.Ink);
    }

    /// What the pointer is on: corners around it, and a line to a label that keeps clear of it.
    private void Label(DayLayout.Tip tip, SizeF size)
    {
        var area = RectangleF.Inflate(tip.Area, 5, 5);
        Corners(area);
        float title = painter.Width(tip.Title, 13, 700), more = tip.More.Length == 0 ? 0 : painter.Width(tip.More, 13) + 12;
        float wide = title + more + 16, tall = 22;
        // To the right of it and above, unless the window ends there.
        bool right = Lead + area.Right + 30 + wide < size.Width - 12, above = Top + area.Y - tall > 10;
        var from = new Vector2(right ? area.Right : area.X, above ? area.Y : area.Bottom);
        var to = from + new Vector2(right ? 18 : -18, above ? -18 : 18);
        var left = Math.Max(8 - Lead, right ? to.X + 8 : to.X - 8 - wide);
        painter.Rule(from, to, 1.5f, side.Ink);
        painter.Rule(to, new(right ? left : left + wide, to.Y), 1.5f, side.Ink);
        painter.Fill(left, to.Y - tall / 2, wide, tall, side.Ink);
        painter.Write(tip.Title, left + 8, to.Y + 4.5f, 13, side.Paper, 700);
        if (more > 0) painter.Write(tip.More, left + 8 + title + 12, to.Y + 4.5f, 13, side.Paper.Faded(0.75f));
    }
}
