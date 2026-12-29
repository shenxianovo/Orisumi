using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Capture.Segments;

public sealed record RunInterval(long Start, long? End);
public sealed record StreamCoverage(long Seq, long Run, string Scope, string Mode, long Start, long? End, string Evidence, string? Detail);
public sealed record StreamContext(IReadOnlyDictionary<long, RunInterval> Runs,
    IReadOnlyList<StreamChannel> Channels, IReadOnlyList<StreamCoverage> Coverage);
// At is where the value takes effect. A baseline read after a missing segment takes effect later than its row was observed.
public sealed record FoldedSpan<T>(long Run, string Key, long Start, long End, T Value, bool IsCleared, long Seq, long At, long ObservedAt);

// One stream, latest revision of each consecutive segment. GapEnd is null only for a group starting at #1.
internal sealed record SegmentGroup(string[] Paths, long? GapEnd)
{
    internal bool StartsAfterGap(string path) => GapEnd.HasValue && path == Paths[0];

    // Keep the row's observed time for provenance. Only a baseline needs this lower bound.
    internal long EffectiveAt(long observedAt) => GapEnd is long end ? Math.Max(end, observedAt) : observedAt;

    // A complete replay can bridge the start of a run or a missing prefix. Disjoint reads cannot fill a hole.
    internal long ReplayStart(long openedAt, long run, string scope, IEnumerable<StreamCoverage> coverage)
    {
        var start = EffectiveAt(openedAt);
        foreach (var read in coverage.Where(c => c.Run == run && c.Scope == scope &&
                     c is { Mode: "replay", Evidence: "complete", End: not null }).OrderByDescending(c => c.End))
        {
            // Android takes the channel opening timestamp as the replay cutoff before opening its writer.
            if (read.End >= start || read.End == openedAt) start = Math.Min(start, read.Start);
        }
        return start;
    }
}

public static class SegmentFolder
{
    public static IReadOnlyList<string> SelectSegments(IReadOnlyList<string> latestPaths, long fromUtcMs, long toUtcMs)
    {
        var paths = new List<string>();
        if (fromUtcMs >= toUtcMs) return paths;
        foreach (var path in latestPaths)
        {
            using var db = SegmentDb.Open(path);
            SegmentContract.Check(db, path);
            using var cmd = db.CreateCommand();
            if (cmd.Scalar("""
                SELECT 1 FROM _segment WHERE
                  (event_time_min<$p1 OR observed_time_min<$p1) AND (event_time_max>=$p0 OR observed_time_max>=$p0)
                UNION ALL SELECT 1 FROM _runs WHERE started_at<$p1 AND coalesce(stopped_at,confirmed_until_at)>=$p0 LIMIT 1
                """, fromUtcMs, toUtcMs) != null) paths.Add(path);
        }
        return paths;
    }

    internal static IEnumerable<SegmentGroup> ContiguousGroups(IReadOnlyList<string> paths)
    {
        var group = new List<string>();
        long previous = 0;
        long? gapEnd = null;
        foreach (var (path, number) in Ordered(paths))
        {
            if (number != previous + 1)
            {
                if (group.Count > 0) yield return new([.. group], gapEnd);
                group.Clear();
                using var db = SegmentDb.Open(path);
                using var cmd = db.CreateCommand();
                gapEnd = (long)cmd.Scalar("SELECT created_at FROM _segment")!;
            }
            group.Add(path);
            previous = number;
        }
        if (group.Count > 0) yield return new([.. group], gapEnd);
    }

    private static IEnumerable<(string Path, long SegmentNo)> Ordered(IReadOnlyList<string> paths)
    {
        return paths.Select(path => (Path: path, Order: Order(path))).GroupBy(s => s.Order.Number)
            .OrderBy(g => g.Key).Select(g =>
            {
                var best = g.MaxBy(s => s.Order.Revision);
                return (best.Path, best.Order.Number);
            });

        static (long Number, long Revision) Order(string path)
        {
            if (SegmentFileName.Parse(Path.GetFileName(path)) is { } file) return (file.SegmentNo, file.Revision);
            using var db = SegmentDb.Open(path);
            SegmentContract.Check(db, path);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT segment_no, revision FROM _segment";
            using var row = cmd.ExecuteReader();
            if (!row.Read()) throw new InvalidDataException($"Missing _segment: {path}");
            return (row.GetInt64(0), row.GetInt64(1));
        }
    }

    public static StreamContext LoadStreamContext(IReadOnlyList<string> segmentPaths, long fromUtcMs, long toUtcMs)
    {
        var runs = new Dictionary<long, RunInterval>();
        var channels = new List<StreamChannel>();
        var coverage = new List<StreamCoverage>();
        // Only the last availability/mode rows of a (run, channel) can be copied at rollover. Preserve real transitions
        // sharing a timestamp, including two opposing availability changes within the same millisecond.
        var latestAvail = new Dictionary<(long, string), StreamChannel>();
        var latestMode = new Dictionary<(long, string), StreamChannel>();
        foreach (var group in ContiguousGroups(segmentPaths))
        foreach (var path in group.Paths)
        {
            if (group.StartsAfterGap(path))
            {
                latestAvail.Clear();
                latestMode.Clear();
            }
            using var db = SegmentDb.Open(path);
            SegmentContract.Check(db, path);
            using var cmd = db.CreateCommand();
            cmd.Execute("BEGIN");
            cmd.CommandText = "SELECT run,started_at,coalesce(stopped_at,confirmed_until_at) FROM _runs";
            using (var r = cmd.ExecuteReader())
                while (r.Read()) runs[r.GetInt64(0)] = new(r.GetInt64(1), r.Number(2));
            var seenAvail = new HashSet<(long, string)>();
            var seenMode = new HashSet<(long, string)>();
            foreach (var row in StreamChannel.Read(db))
            {
                var key = (row.Run, row.Name);
                var hasAvail = row.Available.HasValue;
                var hasMode = row.Mode != null;
                var duplicate = (hasAvail, hasMode) switch
                {
                    (true, true) => !seenAvail.Contains(key) && !seenMode.Contains(key) &&
                        latestAvail.TryGetValue(key, out var pa) && latestMode.TryGetValue(key, out var pm) &&
                        pa with { Seq = row.Seq } == row && pm with { Seq = row.Seq } == row,
                    // Carry may split an earlier combined (available, mode) row when mode changed separately later.
                    (true, false) => !seenAvail.Contains(key) &&
                        latestAvail.TryGetValue(key, out var pa) &&
                        pa.At == row.At && pa.Available == row.Available && pa.Reason == row.Reason,
                    (false, true) => !seenMode.Contains(key) &&
                        latestMode.TryGetValue(key, out var pm) &&
                        pm.At == row.At && pm.Mode == row.Mode && (row.Reason == null || row.Reason == pm.Reason),
                    _ => false
                };
                if (hasAvail) { seenAvail.Add(key); latestAvail[key] = row; }
                if (hasMode) { seenMode.Add(key); latestMode[key] = row; }
                if (!duplicate) channels.Add(row);
            }
            cmd.CommandText = "SELECT seq,run,scope,mode,start_at,end_at,evidence,detail FROM _coverage WHERE start_at<$to AND (end_at IS NULL OR end_at>=$from) ORDER BY seq";
            cmd.Parameters.AddWithValue("$to", toUtcMs);
            cmd.Parameters.AddWithValue("$from", fromUtcMs);
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
                coverage.Add(new(rows.GetInt64(0), rows.GetInt64(1), rows.GetString(2), rows.GetString(3), rows.GetInt64(4),
                    rows.Number(5), rows.GetString(6), rows.Text(7)));
        }
        return new(runs, channels.OrderBy(c => c.Seq).ToArray(), coverage);
    }

    private readonly record struct FieldChange<T>(long Seq, long At, T Value, bool IsCleared, bool IsGone, string Channel, long MaxEnd, long ObservedAt);
    private readonly record struct RawSpan<T>(long Start, long End, long Seq, T Value, bool IsCleared, bool IsGone, long At = 0, long ObservedAt = 0);

    public static IReadOnlyList<FoldedSpan<T>> FoldField<T>(IReadOnlyList<string> segmentPaths, StreamContext context,
        string kind, string field, long fromUtcMs, long toUtcMs, Func<SqliteDataReader, int, T> readValue, T unknownValue,
        string? keyFilter = null)
    {
        var table = SegmentDb.Identifier(kind);
        var column = SegmentDb.Identifier(field);
        var series = new Dictionary<(long Run, string Key), List<FieldChange<T>>>();
        var open = new Dictionary<(long Run, string Key), string>();
        var previousEnds = new Dictionary<long, long?>();
        foreach (var group in ContiguousGroups(segmentPaths))
        foreach (var path in group.Paths)
        {
            using var db = SegmentDb.Open(path);
            SegmentContract.Check(db, path);
            using var cmd = db.CreateCommand();
            cmd.Execute("BEGIN");
            var pending = open.Keys.ToHashSet();
            if (group.StartsAfterGap(path))
            {
                foreach (var key in pending) CapOpen(key);
                pending.Clear();
            }
            var dependency = cmd.Scalar("SELECT channel FROM _fields JOIN _kinds ON kind=_kinds.name WHERE kind=$p0 AND _fields.name=$p1 AND shape='state'", kind, field);
            if (dependency is not string segChannel)
            {
                foreach (var key in pending) CapOpen(key);
                RefreshEnds(cmd);
                continue;
            }
            if (cmd.Scalar("SELECT carry FROM _kinds WHERE name=$p0", kind) is 0L) pending.Clear();
            var cleared = SegmentDb.Columns(db, kind).ContainsKey("cleared") ? "cleared" : "NULL";
            cmd.Parameters.Clear();
            cmd.CommandText = $"SELECT seq,run,key,at,op,{column},unknown,{cleared} FROM {table}" +
                (keyFilter == null ? "" : " WHERE key=$key") + " ORDER BY seq";
            if (keyFilter != null) cmd.Parameters.AddWithValue("$key", keyFilter);
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    SegmentDb.ReadCancellation.Value.ThrowIfCancellationRequested();
                    var seq = r.GetInt64(0);
                    var run = r.GetInt64(1);
                    var key = (Run: run, Key: r.GetString(2));
                    var at = r.GetInt64(3);
                    var op = r.GetString(4);
                    var empty = op != "gone" && SegmentDb.Names(r.Text(7)).Contains(field);
                    var unknown = op != "gone" && SegmentDb.Names(r.Text(6)).Contains(field);
                    if (op != "gone" && !unknown && !empty && r.IsDBNull(5)) continue;
                    var carryStart = op == "carry" ? group.EffectiveAt(at) : at;
                    if (pending.Remove(key))
                    {
                        if (op == "carry")
                        {
                            if (open[key] == segChannel) continue;
                            // Channel dependency changed in this segment's schema: end the prior segment's span at
                            // its confirmed boundary and re-anchor under the new segment's channel declaration.
                            var segEnd = previousEnds.GetValueOrDefault(run) ?? long.MinValue;
                            CapOpen(key);
                            if (segEnd != long.MinValue) carryStart = Math.Max(at, segEnd);
                        }
                        else
                        {
                            CapOpen(key);
                        }
                    }
                    if (op == "gone")
                    {
                        AddChange(key, new(seq, at, default!, false, true, segChannel, long.MaxValue, at));
                        open.Remove(key);
                        continue;
                    }
                    var value = empty ? default! : unknown ? unknownValue : readValue(r, 5);
                    AddChange(key, new(seq, carryStart, value, empty, false, segChannel, long.MaxValue, at));
                    open[key] = segChannel;
                }
            foreach (var key in pending) CapOpen(key);
            RefreshEnds(cmd);
        }

        // Order channel transitions strictly by capture seq so clock rollbacks never invert availability,
        // and terminate a field value at the first subsequent outage rather than resurrecting stale values.
        var channelEvents = context.Channels
            .Where(c => c.Available.HasValue)
            .GroupBy(c => (c.Run, c.Name))
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Seq).ToArray());

        var spans = new List<FoldedSpan<T>>();
        foreach (var ((run, key), rows) in series)
        {
            if (!context.Runs.TryGetValue(run, out var interval) || interval.End == null) continue;
            var raw = new List<RawSpan<T>>();
            var usedChannels = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var nextAt = i + 1 < rows.Count ? rows[i + 1].At : long.MaxValue;
                var start = Math.Max(Math.Max(row.At, interval.Start), fromUtcMs);
                if (row.IsGone)
                {
                    var end = Math.Min(Math.Min(nextAt, interval.End.Value), toUtcMs);
                    if (start < end) raw.Add(new(start, end, row.Seq, default!, false, true));
                    continue;
                }
                if (!string.IsNullOrEmpty(row.Channel)) usedChannels.Add(row.Channel);
                var limit = ChannelEnd(run, row.Channel, row.Seq);
                if (limit == null) continue;
                var spanEnd = Math.Min(Math.Min(Math.Min(nextAt, Math.Min(limit.Value, row.MaxEnd)), interval.End.Value), toUtcMs);
                if (start < spanEnd) raw.Add(new(start, spanEnd, row.Seq, row.Value, row.IsCleared, false, row.At, row.ObservedAt));
            }
            if (raw.Count == 0) continue;

            // Channel outages permanently mask any earlier-seq observation from the outage timestamp onward,
            // even if a clock rollback placed a newer observation earlier on the wall clock.
            foreach (var ch in usedChannels)
            {
                if (!channelEvents.TryGetValue((run, ch), out var events)) continue;
                foreach (var ev in events)
                {
                    if (ev.Available != 0) continue;
                    var maskStart = Math.Max(Math.Max(ev.At, interval.Start), fromUtcMs);
                    var maskEnd = Math.Min(interval.End.Value, toUtcMs);
                    if (maskStart < maskEnd) raw.Add(new(maskStart, maskEnd, ev.Seq, default!, false, true));
                }
            }

            // Sweep-line overlay by seq so clock rollbacks never emit overlapping intervals (later seq wins).
            raw.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Seq.CompareTo(b.Seq));
            var active = new PriorityQueue<RawSpan<T>, long>();
            var folded = new List<FoldedSpan<T>>();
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
                if (!current.IsGone && at < end)
                {
                    // Equal values can have different writers. Keep those boundaries until display-time merging.
                    if (folded.Count > 0 && folded[^1].End == at && folded[^1].Seq == current.Seq)
                        folded[^1] = folded[^1] with { End = end };
                    else
                        folded.Add(new(run, key, at, end, current.Value, current.IsCleared, current.Seq, current.At, current.ObservedAt));
                }
                at = end;
            }
            spans.AddRange(folded);
        }
        return spans.OrderBy(s => s.Start).ThenBy(s => s.Run).ThenBy(s => s.Key, StringComparer.Ordinal).ToArray();

        void AddChange((long Run, string Key) key, FieldChange<T> change)
        {
            if (!series.TryGetValue(key, out var list)) series[key] = list = [];
            list.Add(change);
        }

        void CapOpen((long Run, string Key) key)
        {
            if (!open.Remove(key) || !series.TryGetValue(key, out var list) || list.Count == 0) return;
            var segEnd = previousEnds.GetValueOrDefault(key.Run) ?? long.MinValue;
            var last = list[^1];
            list[^1] = last with { MaxEnd = Math.Min(last.MaxEnd, segEnd) };
        }

        void RefreshEnds(SqliteCommand cmd)
        {
            previousEnds.Clear();
            cmd.Parameters.Clear();
            cmd.CommandText = "SELECT run,coalesce(stopped_at,confirmed_until_at) FROM _runs";
            using var runs = cmd.ExecuteReader();
            while (runs.Read()) previousEnds[runs.GetInt64(0)] = runs.Number(1);
        }

        long? ChannelEnd(long run, string channel, long seq)
        {
            if (string.IsNullOrEmpty(channel)) return long.MaxValue;
            if (!channelEvents.TryGetValue((run, channel), out var events)) return long.MaxValue;
            int lo = 0, hi = events.Length;
            while (lo < hi)
            {
                var mid = lo + (hi - lo) / 2;
                if (events[mid].Seq <= seq) lo = mid + 1;
                else hi = mid;
            }
            if (lo > 0 && events[lo - 1].Available == 0) return null;
            for (var i = lo; i < events.Length; i++)
                if (events[i].Available == 0) return events[i].At;
            return long.MaxValue;
        }
    }

    public static IReadOnlyDictionary<string, SegmentState> FoldLatest(IReadOnlyList<string> segmentPaths, string kind)
    {
        var states = new Dictionary<string, SegmentState>();
        var channels = new ChannelHistory();
        KindSpec? previous = null;
        foreach (var (path, _) in Ordered(segmentPaths))
        {
            using var db = SegmentDb.Open(path);
            SegmentContract.Check(db, path);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT category,source FROM _segment";
            using var r = cmd.ExecuteReader();
            if (!r.Read()) throw new InvalidDataException($"Missing _segment: {path}");
            var schema = SegmentSchema.Read(db, r.GetString(0), r.GetString(1));
            channels.Append(db);
            if (schema.Kinds.FirstOrDefault(k => k.Name == kind) is not { Shape: KindShape.State } spec)
            {
                states.Clear();
                previous = null;
                continue;
            }
            if (previous != null)
            {
                if (spec.CompatibleFieldsFrom(previous) is not { } compatible) states.Clear();
                else
                {
                    var dropped = previous.Fields.Select(f => f.Name).Where(name => !compatible.Contains(name)).ToArray();
                    if (dropped.Length > 0)
                        foreach (var key in states.Keys.ToArray())
                            states[key] = StatePatch.RemoveFields(states[key], dropped);
                }
            }
            StatePatch.Replay(db, spec, states);
            previous = spec;
            channels.Apply(states, spec.Fields);
        }
        return states;
    }
}
