using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Cli.Day;

internal sealed record DayTab(string? Url, string? Title);
internal sealed record DayBrowserFocus(long FocusedAt, DayTab? Tab, FactStamp Stamp);
internal sealed record DayVisit(long At, string? Url, string? Title, string? Transition, string Browser, string Profile, FactRef Ref, long? TitleObservedAt);
internal sealed record DayDownload(long Start, string? Url, string? Path, string? State, FactRef Ref);

internal static class DayBrowser
{
    internal static void Read(string source, IReadOnlyList<FactStream> streams, DeviceDays days)
    {
        var day = days.Range;
        var groups = streams.OrderBy(stream => stream.Id, StringComparer.Ordinal).ToArray();
        var events = days.Events;
        if (days.AttentionTitles is { } titles)
            foreach (var stream in groups)
            {
                var selected = stream.RunSegments(day);
                if (selected.Count > 0) ReadTabs(selected, stream.Id, days, titles);
            }
        bool Want(string kind) => events == null || events.Emits(source) && events.Wants(kind);
        if (Want("visit")) ReadVisits(source, groups, days);
        if (Want("download"))
        {
            var downloads = new Dictionary<(string Key, long Start), DownloadState>();
            foreach (var stream in groups) ReadDownloads(stream, day, downloads);
            foreach (var ((_, start), d) in downloads)
            {
                var url = d.Final ?? d.Url;
                if (events == null) days.At(start).Downloads.Add(new(start, url, d.Path, d.State, d.First.Ref));
                else
                {
                    var name = d.Path?[(d.Path.LastIndexOfAny(['/', '\\']) + 1)..];
                    events.Add(source, "download", start, name is { Length: > 0 } ? name : url, d.First,
                        new() { ["url"] = url, ["path"] = d.Path, ["state"] = d.State });
                }
            }
        }
        if (Want("bookmark_added") || Want("bookmark_used"))
            ReadBookmarks(source, groups, days);
    }

    private static IEnumerable<string[]> ContiguousSegments(string[] paths)
    {
        var start = 0;
        for (var i = 1; i < paths.Length; i++)
        {
            if (SegmentNumber(paths[i]) == SegmentNumber(paths[i - 1]) + 1) continue;
            yield return paths[start..i];
            start = i;
        }
        yield return start == 0 ? paths : paths[start..];
    }

    private readonly record struct Page(string? Browser, string? Profile, string? Url);
    private readonly record struct TitleChange(long At, long Seq, string? Title, long Through = long.MaxValue) : IComparable<TitleChange>
    {
        public int CompareTo(TitleChange other) => (At, Seq).CompareTo((other.At, other.Seq));
    }

    private static Dictionary<Page, List<TitleChange>> ReadTitles(FactStream[] groups)
    {
        var history = new Dictionary<Page, List<TitleChange>>();
        foreach (var stream in groups)
        foreach (var paths in ContiguousSegments(stream.Paths))
        {
            // A gap ends this stream's evidence, without clearing titles observed by another stream.
            var through = long.MaxValue;
            if (paths[^1] != stream.Paths[^1])
            {
                using var db = SegmentRows.Open(paths[^1]);
                using var cmd = db.CreateCommand();
                through = (long)cmd.Scalar("""
                    SELECT coalesce(observed_time_max, (SELECT max(at) FROM visit), created_at) FROM _segment
                    """)!;
            }
            var pages = new Dictionary<string, Page>();
            foreach (var r in SegmentRows.Read(paths, "SELECT key,browser,profile_id,url,title,unknown,op,at,seq FROM page ORDER BY seq"))
            {
                var key = r.GetString(0);
                var op = r.GetString(6);
                if (op == "carry" && pages.ContainsKey(key)) continue;
                // Page identity is also in the key when the first row after a gap only patches the title.
                if (!pages.TryGetValue(key, out var prev) && r.IsDBNull(3) && key.Split('/', 3) is [var browser, var profile, var url])
                    prev = new(browser, profile, url);
                var unknown = SegmentDb.Names(r.Text(5));
                var page = new Page(unknown.Contains("browser") ? null : r.Text(1) ?? prev.Browser,
                    unknown.Contains("profile_id") ? null : r.Text(2) ?? prev.Profile,
                    unknown.Contains("url") ? null : r.Text(3) ?? prev.Url);
                if (op == "gone") pages.Remove(key);
                else pages[key] = page;
                if (op != "gone" && r.IsDBNull(4) && !unknown.Contains("title")) continue;
                if (!history.TryGetValue(page, out var changes)) history.Add(page, changes = []);
                changes.Add(new(r.GetInt64(7), r.GetInt64(8), op == "gone" ? null : r.Text(4), through));
            }
        }
        foreach (var changes in history.Values)
            if (changes.Count > 1) changes.Sort();
        return history;
    }

    private static Dictionary<Page, List<(long Start, long End)>> ReadSyncVisits(DeviceDays days)
    {
        var intervals = new Dictionary<Page, List<(long Start, long End)>>();
        // History has no tab ID. Match the profile from the site run and the time Chrome visited each URL.
        foreach (var source in new[] { "x", "bilibili" })
        foreach (var stream in days.Facts.Sources.GetValueOrDefault(source) ?? [])
        foreach (var r in SegmentRows.Read(stream.Paths, """
            SELECT json_extract(config_json,'$.browser'),json_extract(config_json,'$.profileId'),
                   url.value,s.started_at,s.ended_at
            FROM sync s JOIN _runs USING(run) CROSS JOIN json_each(s.urls_json) url
            WHERE s.started_at < $to AND s.ended_at >= $from
            """, days.Range.From, days.Range.To))
        {
            var page = new Page(r.Text(0), r.Text(1), r.Text(2));
            if (!intervals.TryGetValue(page, out var list)) intervals.Add(page, list = []);
            list.Add((r.GetInt64(3), r.GetInt64(4)));
        }
        return intervals;
    }

    private static void ReadVisits(string source, FactStream[] groups, DeviceDays days)
    {
        var day = days.Range;
        var syncVisits = ReadSyncVisits(days);
        var titles = ReadTitles(groups);
        (string? Title, long? ObservedAt) TitleAt(Page page, long observed)
        {
            if (!titles.TryGetValue(page, out var changes)) return default;
            // The visit and its page can be written in either order within a single observation.
            var index = changes.BinarySearch(new(observed, long.MaxValue, null));
            var next = index < 0 ? ~index : index + 1;
            var current = next - 1;
            while (current >= 0 && changes[current].Through < observed) current--;
            var title = current < 0 ? null : changes[current].Title;
            if (string.IsNullOrEmpty(title))
                for (var i = next; i < changes.Count; i++)
                    if (changes[i].Title is { Length: > 0 } later) return (later, changes[i].At);
            return (title, null);
        }

        // Reinstalling the extension gives the same browser history a new profile ID. The browser numbers visits per profile,
        // so an equal number, URL and time is one record read twice. Two profiles only share a number by chance.
        var visits = new Dictionary<(string Browser, string Id, string? Url, long At), (long Observed, DayVisit Visit)>();
        var synced = new HashSet<(string Browser, string Id, string? Url, long At)>();
        // Streams are ordered by ID, so equal observation times retain the smaller ID.
        foreach (var stream in groups)
        {
            foreach (var r in SegmentRows.Read(stream.Paths, """
                SELECT browser,profile_id,visit_id,url,visited_at,transition,at,seq FROM visit
                WHERE is_local=1 AND visited_at >= $from AND visited_at < $to ORDER BY seq
                """, day.From, day.To))
            {
                var browser = r.GetString(0);
                var profile = r.GetString(1);
                var url = r.Text(3);
                var page = new Page(browser, profile, url);
                var visited = r.GetInt64(4);
                var id = r.Text(2) ?? "";
                var key = (browser, id, url, visited);
                if (syncVisits.TryGetValue(page, out var syncs) && syncs.Any(s => s.Start <= visited && visited <= s.End))
                {
                    if (id.Length > 0) synced.Add(key);
                    continue;
                }
                var observed = r.GetInt64(6);
                var (title, titleAt) = TitleAt(page, observed);
                var visit = new DayVisit(visited, url, title, r.Text(5), browser, profile, new(source, stream.Id, r.GetInt64(7)), titleAt);
                if (id.Length == 0)
                {
                    Add(observed, visit);
                    continue;
                }
                if (!visits.TryGetValue(key, out var existing) || observed < existing.Observed)
                    visits[key] = (observed, visit);
            }
        }
        foreach (var (key, (observed, visit)) in visits)
            if (!synced.Contains(key)) Add(observed, visit);

        void Add(long observed, DayVisit visit)
        {
            if (days.Events is not { } events)
            {
                days.At(visit.At).Visits.Add(visit);
                return;
            }
            var data = new JsonObject
            {
                ["browser"] = visit.Browser, ["profile_id"] = visit.Profile, ["url"] = visit.Url,
                ["title"] = visit.Title, ["transition"] = visit.Transition
            };
            if (visit.TitleObservedAt is long at) data["title_observed_at"] = day.Format(at);
            events.Add(source, "visit", visit.At, visit.Title is { Length: > 0 } ? visit.Title : visit.Url,
                new(observed, visit.Ref), data);
        }
    }

    // The same bookmark or download read under two profile IDs keeps its own ID. IDs count up within a profile,
    // so only together with the time do they name one record.
    private static string WithoutProfile(string key) => key.Split('/', 3) is [var browser, _, var id] ? $"{browser}/{id}" : key;

    private sealed record Bookmark(string? Kind, string? Url, string? Title);

    private static void ReadBookmarks(string source, FactStream[] groups, DeviceDays days)
    {
        var events = days.Events;
        var entries = new Dictionary<(string Item, string Kind, long Time), (string Key, Bookmark Node, FactStamp Stamp)>();
        foreach (var stream in groups)
        {
            var seen = new HashSet<(string Item, string Kind, long Time)>();
            foreach (var paths in ContiguousSegments(stream.Paths))
            {
                var nodes = new Dictionary<string, Bookmark>(StringComparer.Ordinal);
                foreach (var r in SegmentRows.Read(paths, """
                    SELECT key,node_kind,added_at,last_used_at,op,url,title,unknown,at,seq FROM bookmark ORDER BY seq
                    """))
                {
                    var key = r.GetString(0);
                    var op = r.GetString(4);
                    if (op == "gone") { nodes.Remove(key); continue; }
                    var prev = nodes.GetValueOrDefault(key);
                    var unknown = SegmentDb.Names(r.Text(7));
                    var node = nodes[key] = new(
                        unknown.Contains("node_kind") ? null : r.Text(1) ?? prev?.Kind,
                        unknown.Contains("url") ? null : r.Text(5) ?? prev?.Url,
                        unknown.Contains("title") ? null : r.Text(6) ?? prev?.Title);
                    if (op == "carry" || node.Kind != "bookmark") continue;
                    Keep("bookmark_added", r.Number(2));
                    Keep("bookmark_used", r.Number(3));

                    void Keep(string kind, long? time)
                    {
                        if (time is not long at || !days.Range.Contains(at)) return;
                        if (events == null)
                        {
                            var device = days.At(at);
                            (kind == "bookmark_added" ? device.BookmarksAdded : device.BookmarksUsed).Add((WithoutProfile(key), at));
                            return;
                        }
                        if (!events.Wants(kind)) return;
                        var id = (WithoutProfile(key), kind, at);
                        var observed = r.GetInt64(8);
                        // Keep the first seq within a stream, then the earliest observation across streams.
                        if (!seen.Add(id) || entries.TryGetValue(id, out var prior) && prior.Stamp.At <= observed) return;
                        entries[id] = (key, node, new(observed, new(source, stream.Id, r.GetInt64(9))));
                    }
                }
            }
        }
        if (events == null) return;
        foreach (var ((_, kind, at), (key, node, stamp)) in entries)
        {
            var parts = key.Split('/', 3);
            events.Add(source, kind, at, node.Title is { Length: > 0 } ? node.Title : node.Url, stamp, new()
            {
                ["browser"] = parts[0], ["profile_id"] = parts.ElementAtOrDefault(1),
                ["url"] = node.Url, ["title"] = node.Title
            });
        }
    }

    private sealed record DownloadState(long? Start, string? Url, string? Final, string? Path, string? State, FactStamp First);

    private static void ReadDownloads(FactStream stream, QueryRange day, Dictionary<(string Key, long Start), DownloadState> downloads)
    {
        var paths = stream.Paths;
        var active = new Dictionary<string, DownloadState>(StringComparer.Ordinal);
        long? previousSegment = null;
        foreach (var path in paths)
        {
            var segment = SegmentNumber(path);
            if (previousSegment.HasValue && segment != previousSegment + 1)
            {
                foreach (var (key, d) in active) Keep(key, d);
                active.Clear();
            }
            previousSegment = segment;
            var prior = active.Keys.ToHashSet(StringComparer.Ordinal);
            foreach (var r in SegmentRows.Read([path], "SELECT key,started_at,url,final_url,local_path,state,unknown,op,at,seq FROM download ORDER BY seq"))
            {
                var key = r.GetString(0);
                var op = r.GetString(7);
                if (op == "carry" && prior.Contains(key)) continue;
                if (op == "gone")
                {
                    if (active.Remove(key, out var ended)) Keep(key, ended);
                    continue;
                }
                var prev = active.GetValueOrDefault(key);
                // Chrome reuses download IDs. A new start without an observed gone is a different download.
                if (prev?.Start is long previous && r.Number(1) is long started && started != previous)
                {
                    Keep(key, prev);
                    prev = null;
                }
                var unknown = SegmentDb.Names(r.Text(6));
                active[key] = new(
                    unknown.Contains("started_at") ? null : r.Number(1) ?? prev?.Start,
                    unknown.Contains("url") ? null : r.Text(2) ?? prev?.Url,
                    unknown.Contains("final_url") ? null : r.Text(3) ?? prev?.Final,
                    unknown.Contains("local_path") ? null : r.Text(4) ?? prev?.Path,
                    unknown.Contains("state") ? null : r.Text(5) ?? prev?.State,
                    prev?.First ?? new(r.GetInt64(8), new("browser", stream.Id, r.GetInt64(9))));
            }
        }
        foreach (var (key, d) in active) Keep(key, d);

        void Keep(string key, DownloadState d)
        {
            if (d.Start is not long start || start < day.From || start >= day.To) return;
            var identity = (WithoutProfile(key), start);
            if (!downloads.TryGetValue(identity, out var existing) || d.First.At < existing.First.At)
                downloads[identity] = d;
        }
    }

    private sealed record Patch(long Seq, long Obs, long Run, long At, string Table, string Key, string Op,
        string[] Unknown, string? First, string? Second, long MaxEnd);

    private readonly record struct RawSpan(long Start, long End, long Seq, DayBrowserFocus? Focus);

    private static void ReadTabs(IReadOnlyList<string> paths, string stream, DeviceDays days, DayTitles titles)
    {
        var day = days.Range;
        void Add(long start, long end, DayBrowserFocus focus) =>
            days.AddSpan(new DaySpan<DayBrowserFocus>(start, end, focus, focus.Stamp), static (d, s) => d.Tabs.Add(s));

        // Gaps ending before midnight can still invalidate the last known focus.
        var ctx = SegmentFolder.LoadStreamContext(paths, long.MinValue, day.To);
        var runs = ctx.Runs.Where(r => r.Value.Start < day.To && r.Value.End > day.From)
            .ToDictionary(r => r.Key, r => new DaySpan<long>(r.Value.Start, r.Value.End!.Value, r.Key));
        if (runs.Count == 0) return;

        var events = new List<Patch>();
        var seen = new HashSet<(string Table, long Run, string Key)>();
        var runIds = string.Join(',', runs.Keys);
        long? prevSegNo = null;
        var previousEnds = new Dictionary<long, long?>();
        // Index of first event written in the previous segment per run so a segment gap can cap its MaxEnd.
        var lastEventByRun = new Dictionary<long, List<int>>();

        foreach (var path in paths)
        {
            var segNo = SegmentNumber(path);
            var contiguous = prevSegNo == null || segNo == prevSegNo.Value + 1;
            prevSegNo = segNo;
            if (!contiguous)
            {
                foreach (var (runId, indices) in lastEventByRun)
                {
                    var segEnd = previousEnds.GetValueOrDefault(runId) ?? long.MinValue;
                    foreach (var i in indices)
                        events[i] = events[i] with { MaxEnd = Math.Min(events[i].MaxEnd, segEnd) };
                }
                seen.Clear();
            }
            lastEventByRun.Clear();

            long segCreatedAt;
            using (var db = SegmentDb.Open(path))
            using (var cmd = db.CreateCommand())
            {
                segCreatedAt = cmd.Scalar("SELECT created_at FROM _segment") as long? ?? long.MinValue;
                previousEnds.Clear();
                cmd.CommandText = "SELECT run,coalesce(stopped_at,confirmed_until_at) FROM _runs";
                using var runRows = cmd.ExecuteReader();
                while (runRows.Read()) previousEnds[runRows.GetInt64(0)] = runRows.Number(1);
            }

            var prior = seen.ToHashSet();
            foreach (var (table, fields) in new[] { ("browser", "focused_window,NULL"), ("window", "active_tab,NULL"), ("tab", "url,title") })
            {
                foreach (var r in SegmentRows.Read([path], $"""
                    SELECT seq,obs,run,at,key,op,unknown,{fields} FROM "{table}" WHERE run IN ({runIds}) ORDER BY seq
                    """))
                {
                    var runId = r.GetInt64(2);
                    var key = (table, runId, r.GetString(4));
                    var op = r.GetString(5);
                    if (op == "carry" && prior.Contains(key)) continue;
                    seen.Add(key);
                    var at = r.GetInt64(3);
                    if (!contiguous && op == "carry" && segCreatedAt != long.MinValue) at = Math.Max(at, segCreatedAt);
                    var idx = events.Count;
                    events.Add(new(r.GetInt64(0), r.GetInt64(1), runId, at, table, key.Item3,
                        op, SegmentDb.Names(r.Text(6)), r.Text(7), r.Text(8), long.MaxValue));
                    if (!lastEventByRun.TryGetValue(runId, out var list)) lastEventByRun[runId] = list = [];
                    list.Add(idx);
                }
            }
        }

        var patchesByRun = events.ToLookup(p => p.Run);
        var channelsByRun = ctx.Channels.Where(c => c.Name == "tabs" && c.Available.HasValue).ToLookup(c => c.Run);
        var coverageByRun = ctx.Coverage.Where(c => c.Scope == "tabs").ToLookup(c => c.Run);

        foreach (var (runId, runSpan) in runs.OrderBy(p => p.Key))
        {
            var runStart = Math.Max(day.From, runSpan.Start);
            var runEnd = Math.Min(day.To, runSpan.End);
            if (runStart >= runEnd) continue;

            // Timeline items strictly ordered by seq: patch batches, channel outages, snapshot_timeout, and complete snapshots.
            var items = new List<(long Seq, int Kind, long At, long MaxEnd, List<Patch>? Batch)>();
            foreach (var batch in patchesByRun[runId].OrderBy(p => p.Seq).GroupBy(p => p.Obs))
            {
                var list = batch.ToList();
                items.Add((list[0].Seq, 0, list[0].At, list.Min(p => p.MaxEnd), list));
            }
            foreach (var ch in channelsByRun[runId])
                if (ch.Available == 0) items.Add((ch.Seq, 1, ch.At, long.MaxValue, null));
            var maskGaps = new List<(long Start, long End)>();
            foreach (var cov in coverageByRun[runId])
            {
                if (cov.Evidence == "snapshot_timeout")
                {
                    var end = cov.End ?? long.MaxValue;
                    if (end > cov.Start) maskGaps.Add((cov.Start, end));
                    items.Add((cov.Seq, 2, cov.Start, long.MaxValue, null));
                }
                else if (cov.Evidence == "reconciliation_changed")
                {
                    var end = cov.End ?? long.MaxValue;
                    if (end > cov.Start) maskGaps.Add((cov.Start, end));
                }
                else if (cov.Evidence == "complete")
                {
                    items.Add((cov.Seq, 3, cov.Start, long.MaxValue, null));
                }
            }
            items.Sort((a, b) => a.Seq.CompareTo(b.Seq));

            var fields = new Dictionary<(string Key, string Field), (long Seq, long At, string? Value)>();
            var browsers = new HashSet<string>(StringComparer.Ordinal);
            var invalidBeforeSeq = long.MinValue;
            var confirmedSeq = long.MinValue;
            var raw = new List<RawSpan>();

            foreach (var item in items)
            {
                if (item.Kind is 1 or 2) // tabs unavailable or snapshot_timeout
                {
                    invalidBeforeSeq = Math.Max(invalidBeforeSeq, item.Seq);
                    var s = Math.Max(runStart, item.At);
                    if (s < runEnd) raw.Add(new(s, runEnd, item.Seq, null));
                    continue;
                }
                if (item.Kind == 3) // complete snapshot confirms all currently tracked live state
                {
                    confirmedSeq = item.Seq;
                    var s = Math.Max(runStart, item.At);
                    if (s < runEnd) raw.Add(new(s, runEnd, item.Seq, CurrentFocus()));
                    continue;
                }
                foreach (var p in item.Batch!)
                {
                    switch (p.Table)
                    {
                        case "browser":
                            if (p.Op == "gone") browsers.Remove(p.Key); else browsers.Add(p.Key);
                            Apply(p, "focused_window", p.First);
                            break;
                        case "window": Apply(p, "active_tab", p.First); break;
                        case "tab": Apply(p, "url", p.First); Apply(p, "title", p.Second); break;
                    }
                }
                var start = Math.Max(runStart, item.At);
                var end = Math.Min(runEnd, item.MaxEnd);
                if (start < end) raw.Add(new(start, end, item.Seq, CurrentFocus()));
            }

            if (raw.Count == 0) continue;

            // Sweep-line by seq (highest seq wins) so clock-rollback unfocus/outages override earlier focus.
            raw.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Seq.CompareTo(b.Seq));
            var active = new PriorityQueue<RawSpan, long>();
            var resolved = new List<DaySpan<DayBrowserFocus>>();
            var idx = 0;
            var at = long.MinValue;
            while (idx < raw.Count || active.Count > 0)
            {
                if (active.Count == 0) at = raw[idx].Start;
                while (idx < raw.Count && raw[idx].Start == at)
                {
                    active.Enqueue(raw[idx], -raw[idx].Seq);
                    idx++;
                }
                while (active.TryPeek(out var expired, out _) && expired.End <= at) active.Dequeue();
                if (!active.TryPeek(out var current, out _)) continue;
                var end = idx < raw.Count ? Math.Min(current.End, raw[idx].Start) : current.End;
                if (current.Focus is { } focus && at < end) DayTimeline.Append(resolved, new(at, end, focus));
                at = end;
            }

            // Subtract coverage gap intervals (reconciliation_changed / snapshot_timeout) without invalidating post-gap confirmed state.
            var mergedGaps = MergeIntervals(maskGaps);
            foreach (var span in resolved)
            {
                var cursor = span.Start;
                foreach (var (gs, ge) in mergedGaps)
                {
                    if (ge <= cursor) continue;
                    if (gs >= span.End) break;
                    if (gs > cursor) Add(cursor, gs, span.Value);
                    cursor = Math.Max(cursor, ge);
                    if (cursor >= span.End) break;
                }
                if (cursor < span.End) Add(cursor, span.End, span.Value);
            }

            DayBrowserFocus? CurrentFocus()
            {
                DayBrowserFocus? focus = null;
                foreach (var browser in browsers)
                {
                    (long Seq, long At) latest = default;
                    if (Value(browser, "focused_window") is not { Length: > 0 } window) continue;
                    var tab = Value(window, "active_tab");
                    var value = string.IsNullOrEmpty(tab) ? null :
                        new DayTab(Value(tab, "url"), titles.Apply("tab_title", Value(tab, "title")));
                    focus = new(fields[(browser, "focused_window")].At, value,
                        new(latest.At, new("browser", stream, latest.Seq)));

                    string? Value(string key, string field)
                    {
                        if (!fields.TryGetValue((key, field), out var stamp) ||
                            stamp.Seq <= invalidBeforeSeq && confirmedSeq <= invalidBeforeSeq) return null;
                        if (stamp.Seq > latest.Seq) latest = (stamp.Seq, stamp.At);
                        return stamp.Value;
                    }
                }
                return focus;
            }

            void Apply(Patch p, string field, string? value)
            {
                var key = (p.Key, field);
                if (p.Op == "gone") fields.Remove(key);
                else if (p.Unknown.Contains(field)) fields[key] = (p.Seq, p.At, null);
                else if (value != null) fields[key] = (p.Seq, p.At, value);
            }
        }
    }

    private static List<(long Start, long End)> MergeIntervals(List<(long Start, long End)> intervals)
    {
        var merged = new List<(long Start, long End)>();
        foreach (var interval in intervals.OrderBy(g => g.Start).ThenBy(g => g.End))
        {
            if (merged.Count > 0 && interval.Start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, interval.End));
            else
                merged.Add(interval);
        }
        return merged;
    }

    private static long SegmentNumber(string path)
    {
        if (SegmentFileName.Parse(Path.GetFileName(path)) is { } file) return file.SegmentNo;
        using var db = SegmentDb.Open(path);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT segment_no FROM _segment";
        return (long)cmd.ExecuteScalar()!;
    }
}
