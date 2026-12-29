using Orisumi.Capture.Segments;

namespace Orisumi.Query;

internal sealed record BrowserTab(string? Url, string? Title);
internal sealed record BrowserFocus(string Browser, long FocusedAt, BrowserTab? Tab, FactStamp Stamp);

public static partial class BrowserQuery
{
    internal static IEnumerable<Interval<BrowserFocus>> Focus(IEnumerable<FactStream> streams, QueryRange range, TitleRules titles)
    {
        if (range.From >= range.To) yield break;
        foreach (var stream in Ordered(streams))
        foreach (var group in stream.ContiguousGroups())
        foreach (var span in ReadTabs(group, stream.Id, range, titles))
            yield return span;
    }

    private sealed record Patch(long Seq, long Obs, long Run, long At, string Table, string Key, string Op,
        string[] Unknown, string? First, string? Second, long ObservedAt);

    private static IEnumerable<Interval<BrowserFocus>> ReadTabs(SegmentGroup group, string stream, QueryRange range, TitleRules titles)
    {
        // Gaps before the query start can still invalidate the last known focus.
        var ctx = SegmentFolder.LoadStreamContext(group.Paths, long.MinValue, range.To);
        var runs = ctx.Runs.Where(r => r.Value.Start < range.To && r.Value.End > range.From)
            .ToDictionary(r => r.Key, r => new Interval<long>(r.Value.Start, r.Value.End!.Value, r.Key));
        if (runs.Count == 0) yield break;

        var events = new List<Patch>();
        var seen = new HashSet<(string Table, long Run, string Key)>();
        var runIds = string.Join(',', runs.Keys);
        const string browserFields = """
            focused_window,coalesce(browser,(SELECT json_extract(config_json,'$.browser') FROM _runs WHERE run=b.run))
            """;
        foreach (var path in group.Paths)
        {
            var prior = seen.ToHashSet();
            foreach (var (table, fields) in new[] { ("browser", browserFields), ("window", "active_tab,NULL"), ("tab", "url,title") })
            {
                foreach (var r in SegmentRows.Read([path], $"""
                    SELECT seq,obs,run,at,key,op,unknown,{fields} FROM "{table}" b WHERE run IN ({runIds}) ORDER BY seq
                    """))
                {
                    var runId = r.GetInt64(2);
                    var key = (table, runId, r.GetString(4));
                    var op = r.GetString(5);
                    if (op == "carry" && prior.Contains(key)) continue;
                    seen.Add(key);
                    var observed = r.GetInt64(3);
                    var at = op == "carry" ? group.EffectiveAt(observed) : observed;
                    events.Add(new(r.GetInt64(0), r.GetInt64(1), runId, at, table, key.Item3,
                        op, SegmentDb.Names(r.Text(6)), r.Text(7), r.Text(8), observed));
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
            var items = new List<(long Seq, int Kind, long At, List<Patch>? Batch)>();
            foreach (var batch in patchesByRun[runId].OrderBy(p => p.Seq).GroupBy(p => p.Obs))
            {
                var list = batch.ToList();
                items.Add((list[0].Seq, 0, list[0].At, list));
            }
            foreach (var ch in channelsByRun[runId])
                if (ch.Available == 0) items.Add((ch.Seq, 1, ch.At, null));
            var maskGaps = new List<(long Start, long End)>();
            foreach (var cov in coverageByRun[runId])
            {
                if (cov.Evidence == "snapshot_timeout")
                {
                    var end = cov.End ?? long.MaxValue;
                    if (end > cov.Start) maskGaps.Add((cov.Start, end));
                    items.Add((cov.Seq, 2, cov.Start, null));
                }
                else if (cov.Evidence == "reconciliation_changed")
                {
                    var end = cov.End ?? long.MaxValue;
                    if (end > cov.Start) maskGaps.Add((cov.Start, end));
                }
                else if (cov.Evidence == "complete")
                {
                    items.Add((cov.Seq, 3, cov.Start, null));
                }
            }
            items.Sort((a, b) => a.Seq.CompareTo(b.Seq));

            var fields = new Dictionary<(string Key, string Field), (Patch Patch, string? Value)>();
            var browsers = new Dictionary<string, string>(StringComparer.Ordinal);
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
                if (item.Kind == 3) confirmedSeq = item.Seq;
                foreach (var p in item.Batch ?? [])
                {
                    switch (p.Table)
                    {
                        case "browser":
                            if (p.Op == "gone") browsers.Remove(p.Key);
                            else if (p.Second != null) browsers[p.Key] = p.Second;
                            Apply(p, "focused_window", p.First);
                            break;
                        case "window": Apply(p, "active_tab", p.First); break;
                        case "tab": Apply(p, "url", p.First); Apply(p, "title", p.Second); break;
                    }
                }
                var (focus, carried) = CurrentFocus();
                // Even a delayed complete snapshot can only confirm the carried fields from the gap boundary.
                var start = Math.Max(runStart, carried ? group.EffectiveAt(item.At) : item.At);
                if (start < runEnd) raw.Add(new(start, runEnd, (item.Seq, focus)));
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

            (BrowserFocus? Focus, bool Carried) CurrentFocus()
            {
                (BrowserFocus? Focus, bool Carried) result = default;
                foreach (var (browser, product) in browsers)
                {
                    Patch? latest = null;
                    var usesCarry = false;
                    if (Value(browser, "focused_window") is not { Length: > 0 } window) continue;
                    var tab = Value(window, "active_tab");
                    var value = string.IsNullOrEmpty(tab) ? null :
                        new BrowserTab(Value(tab, "url"), titles.Apply("tab_title", Value(tab, "title")));
                    var stamp = new FactStamp(latest!.ObservedAt, new("browser", stream, latest.Seq)) { EffectiveAt = latest.At };
                    result = (new(product, fields[(browser, "focused_window")].Patch.ObservedAt, value, stamp), usesCarry);

                    string? Value(string key, string field)
                    {
                        if (!fields.TryGetValue((key, field), out var stamp) ||
                            stamp.Patch.Seq <= invalidBeforeSeq && confirmedSeq <= invalidBeforeSeq) return null;
                        usesCarry |= stamp.Patch.Op == "carry";
                        if (latest == null || stamp.Patch.Seq > latest.Seq) latest = stamp.Patch;
                        return stamp.Value;
                    }
                }
                return result;
            }

            void Apply(Patch p, string field, string? value)
            {
                var key = (p.Key, field);
                if (p.Op == "gone") fields.Remove(key);
                else if (p.Unknown.Contains(field)) fields[key] = (p, null);
                else if (value != null) fields[key] = (p, value);
            }
        }
    }
}
