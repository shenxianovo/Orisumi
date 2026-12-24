using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Query;

internal sealed record BrowserTab(string? Url, string? Title);
internal sealed record BrowserFocus(long FocusedAt, BrowserTab? Tab, FactStamp Stamp);

public static partial class BrowserQuery
{
    internal static IEnumerable<Interval<BrowserFocus>> Focus(IEnumerable<FactStream> streams, QueryRange range, TitleRules titles)
    {
        if (range.From >= range.To) yield break;
        foreach (var stream in Ordered(streams))
        {
            var paths = stream.RunSegments(range.From, range.To);
            if (paths.Count == 0) continue;
            foreach (var span in ReadTabs(paths, stream.Id, range, titles)) yield return span;
        }
    }

    private sealed record Patch(long Seq, long Obs, long Run, long At, string Table, string Key, string Op,
        string[] Unknown, string? First, string? Second, long MaxEnd);

    private static IEnumerable<Interval<BrowserFocus>> ReadTabs(IReadOnlyList<string> paths, string stream, QueryRange range, TitleRules titles)
    {
        // Gaps before the query start can still invalidate the last known focus.
        var ctx = SegmentFolder.LoadStreamContext(paths, long.MinValue, range.To);
        var runs = ctx.Runs.Where(r => r.Value.Start < range.To && r.Value.End > range.From)
            .ToDictionary(r => r.Key, r => new Interval<long>(r.Value.Start, r.Value.End!.Value, r.Key));
        if (runs.Count == 0) yield break;

        var events = new List<Patch>();
        var seen = new HashSet<(string Table, long Run, string Key)>();
        var runIds = string.Join(',', runs.Keys);
        long? prevSegNo = null;
        var previousEnds = new Dictionary<long, long?>();
        // A gap caps all patches from the preceding segment at its last confirmed time per run.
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
            var runStart = Math.Max(range.From, runSpan.Start);
            var runEnd = Math.Min(range.To, runSpan.End);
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
            var raw = new List<Interval<(long Seq, BrowserFocus? Focus)>>();

            foreach (var item in items)
            {
                if (item.Kind is 1 or 2) // tabs unavailable or snapshot_timeout
                {
                    invalidBeforeSeq = Math.Max(invalidBeforeSeq, item.Seq);
                    var s = Math.Max(runStart, item.At);
                    if (s < runEnd) raw.Add(new(s, runEnd, (item.Seq, null)));
                    continue;
                }
                if (item.Kind == 3) // complete snapshot confirms all currently tracked live state
                {
                    confirmedSeq = item.Seq;
                    var s = Math.Max(runStart, item.At);
                    if (s < runEnd) raw.Add(new(s, runEnd, (item.Seq, CurrentFocus())));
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
                if (start < end) raw.Add(new(start, end, (item.Seq, CurrentFocus())));
            }

            if (raw.Count == 0) continue;

            // A later unfocus or outage also masks the earlier focus after clock rollback.
            var resolved = new List<Interval<BrowserFocus>>();
            foreach (var span in Intervals.Overlay(raw, s => s.Value.Seq))
                if (span.Value.Focus is { } focus) Intervals.Append(resolved, new(span.Start, span.End, focus, focus.Stamp));

            // Subtract coverage gap intervals (reconciliation_changed / snapshot_timeout) without invalidating post-gap confirmed state.
            var mergedGaps = Intervals.Union(maskGaps);
            foreach (var span in resolved)
            {
                if (mergedGaps.Count == 0) yield return span;
                else
                    foreach (var (start, end) in Intervals.Except([(span.Start, span.End)], mergedGaps))
                        yield return span with { Start = start, End = end };
            }

            BrowserFocus? CurrentFocus()
            {
                BrowserFocus? focus = null;
                foreach (var browser in browsers)
                {
                    (long Seq, long At) latest = default;
                    if (Value(browser, "focused_window") is not { Length: > 0 } window) continue;
                    var tab = Value(window, "active_tab");
                    var value = string.IsNullOrEmpty(tab) ? null :
                        new BrowserTab(Value(tab, "url"), titles.Apply("tab_title", Value(tab, "title")));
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
}
