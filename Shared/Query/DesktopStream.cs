using Orisumi.Capture.Segments;

namespace Orisumi.Query;

internal sealed class DesktopStream(string source, string stream, QueryRange range,
    IReadOnlyList<string> paths, StreamContext context)
{
    internal static DesktopStream? Open(string source, FactStream stream, QueryRange range)
    {
        var paths = stream.RunSegments(range.From, range.To);
        return paths.Count == 0 ? null : new(source, stream.Id, range, paths,
            SegmentFolder.LoadStreamContext(paths, range.From, range.To));
    }

    internal IEnumerable<Interval<string>> TimeZones() => ActivityQuery.TimeZones(paths, context, range);

    private FactStamp Stamp<T>(FoldedSpan<T> span) => new(span.ObservedAt, new(source, stream, span.Seq)) { EffectiveAt = span.At };
    private IReadOnlyList<FoldedSpan<string?>> Text(string table, string field, string? key) =>
        SegmentFolder.FoldField(paths, context, table, field, range.From, range.To, (row, i) => row.Text(i), null, key);

    internal IEnumerable<Interval<string>> Outages(string? channel = null)
    {
        foreach (var group in context.Channels.Where(c => c.Available.HasValue && (channel == null || channel == c.Name))
            .GroupBy(c => (c.Run, c.Name)))
        {
            if (!context.Runs.TryGetValue(group.Key.Run, out var run) || run.End is not long runEnd) continue;
            // Later capture sequence wins even if the system clock went backwards.
            var end = Math.Min(range.To, runEnd);
            var changes = group.Select(c => new Interval<StreamChannel>(Math.Max(range.From, Math.Max(run.Start, c.At)), end, c))
                .Where(s => s.Start < s.End);
            foreach (var span in Intervals.Overlay(changes, s => s.Value.Seq))
            {
                var change = span.Value;
                if (change.Available == 0)
                    yield return new(span.Start, span.End, change.Name, new(change.At, new(source, stream, change.Seq)));
            }
        }
    }

    internal IEnumerable<Interval<PresenceState>> States(bool includeOutages = true)
    {
        foreach (var run in context.Runs.Values)
        {
            var start = Math.Max(run.Start, range.From);
            var end = Math.Min(run.End ?? start, range.To);
            if (start < end) yield return new(start, end, new("unknown"));
        }
        // An outage terminates the last AFK value. Preserve the channel row as evidence of the gap.
        if (includeOutages)
            foreach (var span in Outages("afk"))
                yield return new(span.Start, span.End, new("unknown"), span.Stamp);
        foreach (var (field, match, label) in new[] { ("asleep", 1, "asleep"), ("user_active", 0, "session_inactive"), ("locked", 1, "locked") })
        {
            var spans = SegmentFolder.FoldField(paths, context, "system", field, range.From, range.To,
                (row, i) => row.Number(i), null, "");
            foreach (var span in spans)
                if (span.Value == match) yield return new(span.Start, span.End, new(label), Stamp(span));
        }
        var estimated = SegmentRows.Read(paths, "SELECT seq FROM system WHERE via LIKE 'hb:estimated:%'")
            .Select(r => r.GetInt64(0)).ToHashSet();
        foreach (var span in Text("system", "afk_state", ""))
            yield return new(span.Start, span.End, new(span.Value ?? "unknown",
                span.Value == "active" && estimated.Contains(span.Seq)), Stamp(span));
    }

    private Dictionary<(long, string), Entity<AppInfo>>? processes;
    private readonly Dictionary<(long, string), Entity<AppInfo>> referenced = [];
    internal IEnumerable<Entity<AppInfo>> ReferencedProcesses => referenced.Values;

    private ForegroundApp Resolve(long run, string? key)
    {
        if (string.IsNullOrEmpty(key)) return new(null, new(null, null), key == null ? ForegroundStatus.Unknown : ForegroundStatus.None);
        if (!referenced.TryGetValue((run, key), out var process))
        {
            processes ??= Processes();
            process = processes.GetValueOrDefault((run, key)) ??
                new(new(source, stream, run, "process", key), new(null, null));
            referenced.Add((run, key), process);
        }
        return new(process.Id, process.Value, ForegroundStatus.Known);
    }

    private Dictionary<(long, string), Entity<AppInfo>> Processes()
    {
        var fields = new Dictionary<(long Run, string Key), (string? Name, string? Id, string? Path, FactStamp Stamp)>();
        foreach (var r in SegmentRows.Read(paths, """
            SELECT run,key,app_name,app_id,executable_path,at,seq FROM process
            WHERE app_name IS NOT NULL OR app_id IS NOT NULL OR executable_path IS NOT NULL ORDER BY seq
            """))
        {
            var key = (r.GetInt64(0), r.GetString(1));
            var prior = fields.GetValueOrDefault(key);
            fields[key] = (r.Text(2) ?? prior.Name, r.Text(3) ?? prior.Id, r.Text(4) ?? prior.Path,
                new(r.GetInt64(5), new(source, stream, r.GetInt64(6))));
        }
        return fields.ToDictionary(p => p.Key, p =>
        {
            var (name, id, path, stamp) = p.Value;
            var exe = source == "windows" ? FileName(path) : null;
            var app = new AppInfo(string.IsNullOrEmpty(name) ? exe : name, string.IsNullOrEmpty(id) ? exe?.ToLowerInvariant() : id);
            return new Entity<AppInfo>(new(source, stream, p.Key.Run, "process", p.Key.Key), app, stamp);
        });
    }

    private static string? FileName(string? path) =>
        path is { Length: > 0 } ? path[(path.LastIndexOfAny(['/', '\\']) + 1)..] : null;

    internal IEnumerable<(long Run, Interval<ForegroundApp> Span)> Foreground()
    {
        foreach (var s in Text("focus", "process", ""))
            yield return (s.Run, new(s.Start, s.End, Resolve(s.Run, s.Value), Stamp(s)));
    }

    // An empty ID means there is no window. Null means the focus is unknown.
    private sealed record WindowTitle(string? Id, string? Text);

    internal IEnumerable<Interval<ActivityWindow>> Windows(TitleRules titles)
    {
        var owners = new Dictionary<(long, string), string>();
        foreach (var r in SegmentRows.Read(paths, "SELECT run,key,process FROM window WHERE process IS NOT NULL ORDER BY seq"))
            owners[(r.GetInt64(0), r.GetString(1))] = r.GetString(2);

        var foreground = Foreground().ToLookup(s => s.Run, s => s.Span);
        var focus = Text("focus", "window", "").ToLookup(s => s.Run);
        var titleChanges = Text("window", "title", null).ToLookup(s => (s.Run, s.Key));
        foreach (var run in context.Runs.Keys.Order())
        {
            var apps = Intervals.Overlay(foreground[run]);
            var focused = Intervals.Overlay(focus[run].Select(s => new Interval<string?>(s.Start, s.End, s.Value, Stamp(s))));
            var windowTitles = new List<Interval<WindowTitle>>();
            foreach (var group in focused.GroupBy(span => span.Value))
            {
                if (group.Key is not { Length: > 0 } id)
                {
                    windowTitles.AddRange(group.Select(span => new Interval<WindowTitle>(span.Start, span.End,
                        new(span.Value, null), span.Stamp)));
                    continue;
                }
                var changes = Intervals.Overlay(titleChanges[(run, id)].Select(t => new Interval<string?>(t.Start, t.End, t.Value, Stamp(t))));
                foreach (var (start, end, window, title) in Intervals.Align(group.ToArray(), changes))
                    if (window is not null) windowTitles.Add(new(start, end, new(window.Value, title?.Value), FactStamp.Latest(window.Stamp, title?.Stamp)));
            }
            foreach (var (start, end, app, window) in Intervals.Align(apps, windowTitles.OrderBy(span => span.Start).ToArray()))
            {
                if (app is null) continue;
                var value = app.Value.App;
                string? title = null;
                var stamp = app.Stamp;
                if (app.Value.Process is { } process && window is not null &&
                    (string.IsNullOrEmpty(window.Value.Id) || process.Key == owners.GetValueOrDefault((run, window.Value.Id))))
                {
                    stamp = FactStamp.Latest(stamp, window.Stamp);
                    title = window.Value.Id == "" ? "" : titles.Apply("window_title", window.Value.Text, value.Id);
                }
                yield return new(start, end, new(value, title), stamp);
            }
        }
    }

    internal IEnumerable<Interval<AudioOutput>> Audio(bool playingOnly = false)
    {
        var output = SegmentFolder.FoldField(paths, context, "audio_session", "output_active", range.From, range.To,
            (row, i) => row.Number(i), null);
        if (output.Count == 0 || playingOnly && !output.Any(s => s.Value == 1)) yield break;
        // Client identity and its link to an application can arrive separately from output changes.
        var clients = new Dictionary<(long, string), (string? Process, string? Name, string? Path, string? Id)>();
        foreach (var r in SegmentRows.Read(paths, """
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
            if (playingOnly && span.Value != 1) continue;
            var client = clients.GetValueOrDefault((span.Run, span.Key));
            var (process, app, _) = Resolve(span.Run, client.Process);
            var exe = FileName(client.Path);
            var remote = RemoteDesktop.IsClient(app) || RemoteDesktop.IsClient(client.Id) || RemoteDesktop.IsClient(exe);
            var name = app.Name ?? client.Name;
            var id = app.Id ?? (string.IsNullOrEmpty(client.Id) ? null : client.Id);
            var info = new AppInfo(string.IsNullOrEmpty(name) ? exe : name, id ?? (source == "windows" ? exe?.ToLowerInvariant() : null));
            var session = new EntityKey(source, stream, span.Run, "audio_session", span.Key);
            yield return new(span.Start, span.End, new(session, process, info, span.Value switch
                { 1 => true, 0 => false, _ => null }, remote), Stamp(span));
        }
    }
}
