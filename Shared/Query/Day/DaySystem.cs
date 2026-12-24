using Orisumi.Capture.Segments;

namespace Orisumi.Query.Day;

internal sealed record DayApp(string? Name, string? Id);
internal sealed record DayWindow(DayApp App, string? Title);

internal static class DaySystem
{
    private sealed record Foreground(string? Process, DayApp App);
    private sealed record Focus(long? HasWindow, string? Id, string? Process);
    private sealed record WindowTitle(Focus Focus, string? Text);
    private static readonly DayApp NoApp = new(null, null);

    internal static void Read(string source, IReadOnlyList<FactStream> streams, DeviceDays days)
    {
        if (days.Events is { } events)
        {
            if (events.Wants("key_press") || events.Wants("mouse_press"))
                GenericReader.ReadEvents(source, streams, days.Range, events, kind => kind is "key_press" or "mouse_press");
            if (!events.Wants("presence") && !events.Wants("attention")) return;
        }
        foreach (var stream in streams) ReadStream(source, stream, days);
    }

    private static void ReadStream(string source, FactStream stream, DeviceDays days)
    {
        var day = days.Range;
        FactStamp Stamp<T>(FoldedSpan<T> span) => new(span.At, new(source, stream.Id, span.Seq));
        void Presence(long start, long end, string value, FactStamp? stamp = null, bool estimated = false) =>
            days.AddSpan(new DaySpan<DayState>(start, end, new(value, estimated), stamp), static (d, s) => d.Presence.Add(s));

        if (days.Events == null)
        {
            foreach (var r in SegmentRows.Read(stream.Paths, """
                SELECT at,0 FROM key_press WHERE at >= $from AND at < $to
                UNION ALL SELECT at,1 FROM mouse_press WHERE at >= $from AND at < $to
                """, day.From, day.To))
            {
                var device = days.At(r.GetInt64(0));
                if (r.GetInt64(1) == 0) device.KeyPresses++;
                else device.MousePresses++;
            }
        }
        var selected = stream.RunSegments(day.From, day.To);
        if (selected.Count == 0) return;
        var ctx = SegmentFolder.LoadStreamContext(selected, day.From, day.To);
        foreach (var run in ctx.Runs.Values)
        {
            var start = Math.Max(run.Start, day.From);
            var end = Math.Min(run.End ?? start, day.To);
            if (start < end) Presence(start, end, "unknown");
        }
        // FoldField terminates the prior afk value at an outage. Retain that row for the resulting unknown span,
        // up to the channel's next change in the same run so a later gap does not point back at a recovered outage.
        if (days.Events != null)
            foreach (var group in ctx.Channels.Where(ch => ch is { Name: "afk", Available: not null }).GroupBy(ch => ch.Run))
            {
                if (!ctx.Runs.TryGetValue(group.Key, out var run) || run.End is not long runEnd) continue;
                var changes = group.OrderBy(ch => ch.At).ThenBy(ch => ch.Seq).ToArray();
                for (var i = 0; i < changes.Length; i++)
                    if (changes[i].Available == 0)
                        Presence(Math.Max(run.Start, changes[i].At), i + 1 < changes.Length ? changes[i + 1].At : runEnd,
                            "unknown", new(changes[i].At, new(source, stream.Id, changes[i].Seq)));
            }
        foreach (var (field, match, label) in new[] { ("asleep", 1, "asleep"), ("user_active", 0, "session_inactive"), ("locked", 1, "locked") })
        {
            var spans = SegmentFolder.FoldField(selected, ctx, "system", field, day.From, day.To,
                (row, i) => row.Number(i), null, "", respectChannel: true);
            foreach (var span in spans)
                if (span.Value == match) Presence(span.Start, span.End, label, Stamp(span));
        }
        var estimated = SegmentRows.Read(selected, "SELECT seq FROM system WHERE via LIKE 'hb:estimated:%'")
            .Select(r => r.GetInt64(0)).ToHashSet();
        foreach (var span in Text("system", "afk_state", ""))
            Presence(span.Start, span.End, span.Value ?? "unknown", Stamp(span), span.Value == "active" && estimated.Contains(span.Seq));
        if (!days.NeedsIdleFacts && days.AttentionTitles == null) return;
        if (days.Events == null)
            foreach (var span in Text("system", "time_zone", ""))
                if (span.Value is { Length: > 0 } zone)
                    days.AddSpan(new DaySpan<string>(span.Start, span.End, zone), static (d, s) => d.TimeZones.Add(s.Value));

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
        if (days.NeedsIdleFacts) ReadAudio();
        if (days.AttentionTitles is not { } titles) return;

        var owners = new Dictionary<string, string>();
        foreach (var r in SegmentRows.Read(selected, "SELECT key,process FROM window WHERE process IS NOT NULL ORDER BY seq"))
            owners[r.GetString(0)] = r.GetString(1);

        var foreground = Text("focus", "process", "").ToLookup(s => s.Run);
        var focus = Text("focus", "window", "").ToLookup(s => s.Run);
        var titleChanges = Text("window", "title", null).ToLookup(s => (s.Run, s.Key));
        foreach (var run in ctx.Runs.Keys.Order())
        {
            var apps = DayTimeline.Overlay(foreground[run].Select(s => new DaySpan<Foreground>(s.Start, s.End, App(s.Value), Stamp(s))));
            var focused = DayTimeline.Overlay(focus[run].Select(s => new DaySpan<Focus>(s.Start, s.End,
                s.Value is { Length: > 0 } id ? new(1, id, owners.GetValueOrDefault(id)) : new(s.Value == "" ? 0 : null, null, null), Stamp(s))));
            var windowTitles = new List<DaySpan<WindowTitle>>();
            foreach (var group in focused.GroupBy(span => span.Value))
            {
                if (group.Key.Id is not { } id)
                {
                    windowTitles.AddRange(group.Select(span => new DaySpan<WindowTitle>(span.Start, span.End,
                        new(span.Value, span.Value.HasWindow == 0 ? "" : null), span.Stamp)));
                    continue;
                }
                var changes = DayTimeline.Overlay(titleChanges[(run, id)].Select(t => new DaySpan<string?>(t.Start, t.End, t.Value, Stamp(t))));
                foreach (var (start, end, window, title) in DayTimeline.Align(group.ToArray(), changes))
                    if (window is not null) windowTitles.Add(new(start, end, new(window.Value, title?.Value), FactStamp.Latest(window.Stamp, title?.Stamp)));
            }
            foreach (var (start, end, app, window) in DayTimeline.Align(apps, windowTitles.OrderBy(span => span.Start).ToArray()))
            {
                if (app is null) continue;
                var value = app.Value.App;
                string? title = null;
                var stamp = app.Stamp;
                if (app.Value.Process is { } process && window is not null &&
                    (window.Value.Focus.HasWindow != 1 || process == window.Value.Focus.Process))
                {
                    stamp = FactStamp.Latest(stamp, window.Stamp);
                    title = window.Value.Focus.HasWindow == 0 ? "" : titles.Apply("window_title", window.Value.Text, value.Id);
                }
                days.AddSpan(new DaySpan<DayWindow>(start, end, new(value, title), stamp),
                    static (d, s) => DayTimeline.Append(d.Windows, s));
            }
        }

        IReadOnlyList<FoldedSpan<string?>> Text(string table, string field, string? key) =>
            SegmentFolder.FoldField(selected, ctx, table, field, day.From, day.To, (row, i) => row.Text(i), null, key);

        void ReadAudio()
        {
            var output = SegmentFolder.FoldField(selected, ctx, "audio_session", "output_active", day.From, day.To,
                (row, i) => row.Number(i), null);
            if (!output.Any(s => s.Value == 1)) return;
            // Client identity and its link to an application can arrive separately from output changes.
            var clients = new Dictionary<(long, string), (string? Process, string? Name, string? Path, string? Id)>();
            foreach (var r in SegmentRows.Read(selected, """
                SELECT run,key,process,app_name,executable_path,app_id FROM audio_session
                WHERE process IS NOT NULL OR app_name IS NOT NULL OR executable_path IS NOT NULL OR app_id IS NOT NULL ORDER BY seq
                """))
            {
                var key = (r.GetInt64(0), r.GetString(1));
                var prior = clients.GetValueOrDefault(key);
                clients[key] = (r.Text(2) ?? prior.Process, r.Text(3) ?? prior.Name, r.Text(4) ?? prior.Path, r.Text(5) ?? prior.Id);
            }
            foreach (var span in output)
            {
                if (span.Value != 1) continue;
                var client = clients.GetValueOrDefault((span.Run, span.Key));
                var app = App(client.Process).App;
                // A remote desktop client plays the controlled device's sound, which that device records itself.
                var exe = client.Path is { Length: > 0 } file ? file[(file.LastIndexOfAny(['/', '\\']) + 1)..].ToLowerInvariant() : null;
                if (RemoteDesktop.IsClient(app) || RemoteDesktop.IsClient(client.Id) || RemoteDesktop.IsClient(exe)) continue;
                var name = app.Name ?? client.Name;
                if (string.IsNullOrEmpty(name) && client.Path is { Length: > 0 } path)
                    name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
                days.Accompany(span.Start, span.End, "audio_playing", Stamp(span).Ref,
                    string.IsNullOrEmpty(name) ? null : name, span.At);
            }
        }

        Foreground App(string? key)
        {
            if (string.IsNullOrEmpty(key)) return new(null, NoApp);
            var (name, id, path) = processes.GetValueOrDefault(key);
            var exe = source == "windows" && path is { Length: > 0 } ? path[(path.LastIndexOfAny(['/', '\\']) + 1)..] : null;
            return new(key, new(string.IsNullOrEmpty(name) ? exe : name, string.IsNullOrEmpty(id) ? exe?.ToLowerInvariant() : id));
        }
    }
}
