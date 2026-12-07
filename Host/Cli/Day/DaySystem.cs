using Orisumi.Capture.Segments;

namespace Orisumi.Cli.Day;

internal sealed record DayApp(string? Name, string? Id);
internal sealed record DayWindow(DayApp App, string? Title);

internal static class DaySystem
{
    private sealed record Foreground(string? Process, DayApp App);
    private sealed record Focus(long? HasWindow, string? Id, string? Process);
    private sealed record WindowTitle(Focus Focus, string? Text);
    private static readonly DayApp NoApp = new(null, null);

    internal static void ReadInto(string[] paths, DayRange day, DayTitles titles, string source, DayDevice device)
    {
        var selected = SegmentFolder.SelectSegments(paths, day.From, day.To);
        if (selected.Count == 0) return;
        var ctx = SegmentFolder.LoadStreamContext(selected, day.From, day.To);
        foreach (var run in ctx.Runs.Values)
        {
            var start = Math.Max(run.Start, day.From);
            var end = Math.Min(run.End ?? start, day.To);
            if (start < end) device.Presence.Add(new(start, end, "unknown"));
        }
        foreach (var (field, match, label) in new[] { ("asleep", 1, "asleep"), ("user_active", 0, "session_inactive"), ("locked", 1, "locked") })
        {
            var spans = SegmentFolder.FoldField(selected, ctx, "system", field, day.From, day.To,
                (row, i) => row.Number(i), null, "", respectChannel: true);
            foreach (var span in spans)
                if (span.Value == match) device.Presence.Add(new(span.Start, span.End, label));
        }
        foreach (var span in Text("system", "afk_state", ""))
            device.Presence.Add(new(span.Start, span.End, span.Value ?? "unknown"));
        foreach (var span in Text("system", "time_zone", ""))
            if (span.Value is { Length: > 0 } zone) device.TimeZones.Add(zone);

        var processes = new Dictionary<string, (string? Name, string? Id, string? Path)>();
        foreach (var r in SegmentRows.Read(selected, """
            SELECT key,app_name,app_id,executable_path FROM process
            WHERE app_name IS NOT NULL OR app_id IS NOT NULL OR executable_path IS NOT NULL ORDER BY seq
            """))
        {
            var key = r.GetString(0);
            var prev = processes.GetValueOrDefault(key);
            processes[key] = (r.Text(1) ?? prev.Name, r.Text(2) ?? prev.Id, r.Text(3) ?? prev.Path);
        }
        var owners = new Dictionary<string, string>();
        foreach (var r in SegmentRows.Read(selected, "SELECT key,process FROM window WHERE process IS NOT NULL ORDER BY seq"))
            owners[r.GetString(0)] = r.GetString(1);

        var foreground = Text("focus", "process", "").ToLookup(s => s.Run);
        var focus = Text("focus", "window", "").ToLookup(s => s.Run);
        var titleChanges = Text("window", "title", null).ToLookup(s => (s.Run, s.Key));
        foreach (var run in ctx.Runs.Keys.Order())
        {
            var apps = DayTimeline.Overlay(foreground[run].Select(s => new DaySpan<Foreground>(s.Start, s.End, App(s.Value))));
            var focused = DayTimeline.Overlay(focus[run].Select(s => new DaySpan<Focus>(s.Start, s.End,
                s.Value is { Length: > 0 } id ? new(1, id, owners.GetValueOrDefault(id)) : new(s.Value == "" ? 0 : null, null, null))));
            var windowTitles = new List<DaySpan<WindowTitle>>();
            foreach (var group in focused.GroupBy(span => span.Value))
            {
                if (group.Key.Id is not { } id)
                {
                    windowTitles.AddRange(group.Select(span => new DaySpan<WindowTitle>(span.Start, span.End,
                        new(span.Value, span.Value.HasWindow == 0 ? "" : null))));
                    continue;
                }
                var changes = DayTimeline.Overlay(titleChanges[(run, id)].Select(t => new DaySpan<string?>(t.Start, t.End, t.Value)));
                foreach (var (start, end, window, title) in DayTimeline.Align(group.ToArray(), changes))
                    if (window is not null) windowTitles.Add(new(start, end, new(window.Value, title?.Value)));
            }
            foreach (var (start, end, app, window) in DayTimeline.Align(apps, windowTitles.OrderBy(span => span.Start).ToArray()))
            {
                if (app is null) continue;
                var value = app.Value.App;
                string? title = null;
                if (app.Value.Process is { } process && window is not null)
                {
                    if (window.Value.Focus.HasWindow == 0) title = "";
                    else if (process == window.Value.Focus.Process)
                        title = titles.Apply("window_title", window.Value.Text, value.Id);
                }
                DayTimeline.Append(device.Windows, new(start, end, new(value, title)));
            }
        }

        IReadOnlyList<FoldedSpan<string?>> Text(string table, string field, string? key) =>
            SegmentFolder.FoldField(selected, ctx, table, field, day.From, day.To, (row, i) => row.Text(i), null, key);

        Foreground App(string? key)
        {
            if (string.IsNullOrEmpty(key)) return new(null, NoApp);
            var (name, id, path) = processes.GetValueOrDefault(key);
            var exe = source == "windows" && path is { Length: > 0 } ? path[(path.LastIndexOfAny(['/', '\\']) + 1)..] : null;
            return new(key, new(string.IsNullOrEmpty(name) ? exe : name, string.IsNullOrEmpty(id) ? exe?.ToLowerInvariant() : id));
        }
    }
}
