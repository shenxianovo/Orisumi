using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Cli.Migrate;

// Source readers schedule observations before writing so backfilled events and overlapping
// runs land in the correct UTC month while preserving intra-run capture sequence across clock rollbacks.
internal sealed class V5SegmentBuilder(Store store, StreamSchema schema, string stream, DatabaseHost host, long created)
{
    private sealed record Entry(long At, long Run, long Order, int Index, Action<SegmentRound>? Write);

    private readonly Dictionary<string, KindSpec> kinds = schema.Kinds.ToDictionary(k => k.Name);
    private readonly Dictionary<string, Dictionary<string, SegmentState>> states =
        schema.Kinds.Where(k => k.Shape == KindShape.State).ToDictionary(k => k.Name, _ => new Dictionary<string, SegmentState>());
    private readonly HashSet<(long, string)> unavailable = [];
    private readonly List<Entry> timeline = [];
    private readonly Dictionary<long, object?[]> runs = [];
    private readonly Dictionary<(long Run, string Name), (long At, int Available, string? Reason)> latestAvail = [];
    private readonly Dictionary<(long Run, string Name), (long At, string Mode, string? Reason)> latestMode = [];
    private long seq;
    private long? firstRun;

    internal void Register(object?[] row)
    {
        var run = (long)row[0]!;
        runs.Add(run, row);
        var start = (long)row[1]!;
        if (firstRun == null || start < Start(firstRun.Value)) firstRun = run;
        timeline.Add(new(start, run, long.MinValue, timeline.Count, null));
        // If a run ends or was confirmed in a later UTC month than its start, ensure that month gets a closing _runs row.
        var end = row[2] as long? ?? row[3] as long?;
        if (end is long e && e > start && MonthOf(e) > MonthOf(start))
            timeline.Add(new(e, run, long.MaxValue, timeline.Count, null));
    }

    internal long FirstRun => firstRun ?? throw new InvalidDataException("Observation without a capture run");
    internal long Start(long run) => (long)runs[run][1]!;

    internal long RunForTime(long at)
    {
        long? best = null;
        var bestStart = long.MinValue;
        foreach (var (id, row) in runs)
        {
            var s = (long)row[1]!;
            if (s <= at && s >= bestStart) { best = id; bestStart = s; }
        }
        return best ?? FirstRun;
    }

    internal void Add(long run, long at, long order, Action<SegmentRound> write)
    {
        if (!runs.ContainsKey(run)) throw new InvalidDataException($"Unknown capture run {run}");
        timeline.Add(new(at, run, order, timeline.Count, write));
    }

    internal void Channel(long run, long at, long order, string name, int? available, string? mode, string? reason)
    {
        Add(run, at, order, r =>
        {
            r.WriteChannel(at, name, available, mode, reason);
            if (available.HasValue) latestAvail[(run, name)] = (at, available.Value, reason);
            if (mode != null) latestMode[(run, name)] = (at, mode, reason);
        });
    }

    internal void Finish()
    {
        if (timeline.Count == 0) timeline.Add(new(created, 0, 0, 0, null));

        // Compute monotonic effective sort timestamp within each run so intra-run clock rollbacks
        // never invert v5 run_sequence order while keeping each row's true wall-clock timestamp.
        var scheduled = new List<(long SortAt, Entry Item)>(timeline.Count);
        foreach (var group in timeline.GroupBy(e => e.Run))
        {
            var monotonic = long.MinValue;
            foreach (var item in group.OrderBy(e => e.Order).ThenBy(e => e.Index))
            {
                monotonic = Math.Max(monotonic, item.At);
                scheduled.Add((monotonic, item));
            }
        }

        var months = scheduled.OrderBy(e => e.SortAt).ThenBy(e => e.Item.Run).ThenBy(e => e.Item.Order).ThenBy(e => e.Item.Index)
            .GroupBy(e => MonthOf(e.SortAt)).ToArray();

        var number = 0;
        for (var m = 0; m < months.Length; m++)
        {
            var month = months[m];
            var items = month.ToArray();
            var first = items[0].SortAt;
            var last = items[^1].SortAt;
            var nextMonthStart = m + 1 < months.Length
                ? new DateTimeOffset(months[m + 1].Key.Year, months[m + 1].Key.Month, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()
                : long.MaxValue;
            var segBoundary = m + 1 < months.Length ? nextMonthStart : last;
            var path = store.SegmentFile(schema.Category, schema.Source, stream, new(++number, month.Key));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Store.CreateDatabaseFile(path);
            using (var db = SegmentDb.Open(path, writable: true))
            {
                db.Transaction(cmd =>
                {
                    SegmentSchema.Create(cmd, schema);
                    cmd.Execute("""
                        INSERT INTO _segment(singleton,contract_version,category,stream_id,source,segment_no,revision,schema_hash,
                            platform,hardware_uuid,machine_guid,created_at,sealed_at)
                        VALUES(1,1,$p0,$p1,$p2,$p3,1,$p4,$p5,$p6,$p7,$p8,$p9)
                        """, schema.Category, stream, schema.Source, number, schema.SchemaHash, host.Platform, host.HardwareUuid,
                        host.MachineGuid, first, last);
                    var written = new HashSet<long>();
                    void RunRow(long run)
                    {
                        if (!written.Add(run)) return;
                        var orig = runs[run];
                        var start = (long)orig[1]!;
                        var stopped = orig[2] as long?;
                        var confirmed = orig[3] as long?;
                        // Do not leak a future month's stopped_at/confirmed_until_at into an earlier sealed segment.
                        var continuesAfterMonth = m + 1 < months.Length &&
                            (stopped == null || stopped.Value >= nextMonthStart || (confirmed.HasValue && confirmed.Value >= nextMonthStart));
                        object?[] clamped = continuesAfterMonth
                            ? [orig[0], orig[1], null, confirmed.HasValue ? Math.Min(confirmed.Value, Math.Max(start, segBoundary)) : (long?)Math.Max(start, segBoundary),
                               null, null, orig[6], orig[7], orig[8]]
                            : orig;
                        cmd.InsertRow("_runs", clamped);
                    }
                    void Write(long run, Action<SegmentRound> write)
                    {
                        RunRow(run);
                        var round = new SegmentRound(cmd, kinds, run, seq, states, unavailable, defaultEventTimeToObservation: true);
                        write(round);
                        round.SaveBounds();
                        round.Publish();
                        seq = round.LastWritten ?? seq;
                    }

                    if (number > 1)
                    {
                        // Carry latest availability and mode separately with their own true timestamps, matching online writer.
                        var channelKeys = latestAvail.Keys.Union(latestMode.Keys).OrderBy(k => k.Run).ThenBy(k => k.Name, StringComparer.Ordinal);
                        foreach (var key in channelKeys)
                        {
                            var runEnd = runs[key.Run][2] as long? ?? runs[key.Run][3] as long?;
                            if (key.Run != items[0].Item.Run && !(runEnd.HasValue && runEnd.Value >= first)) continue;
                            var hasA = latestAvail.TryGetValue(key, out var a);
                            var hasM = latestMode.TryGetValue(key, out var md);
                            if (hasA && hasM && a.At == md.At)
                                Write(key.Run, r => r.WriteChannel(a.At, key.Name, a.Available, md.Mode, a.Reason ?? md.Reason));
                            else
                            {
                                if (hasA) Write(key.Run, r => r.WriteChannel(a.At, key.Name, a.Available, null, a.Reason));
                                if (hasM) Write(key.Run, r => r.WriteChannel(md.At, key.Name, null, md.Mode, md.Reason));
                            }
                        }
                        foreach (var (kind, objects) in states.Where(s => kinds[s.Key].Carry))
                        foreach (var (key, state) in objects.ToArray())
                        {
                            if (kind == "download" && state.Values.GetValueOrDefault("state") is "complete" or "interrupted") continue;
                            foreach (var group in state.Provenance.GroupBy(f => (f.Value.Run, f.Value.At)))
                            {
                                var values = group.ToDictionary(f => f.Key, f => state.Values.GetValueOrDefault(f.Key));
                                var unknown = values.Keys.Where(state.Unknown.Contains).ToArray();
                                var cleared = values.Where(f => f.Value == null && !state.Unknown.Contains(f.Key)).Select(f => f.Key).ToArray();
                                Write(group.Key.Run, r => r.WriteState(kind, key, "carry", group.Key.At, "carry", values, unknown, cleared,
                                    eventAtUtcMs: group.Key.At));
                            }
                            if (state.Provenance.Count == 0)
                                Write(state.Run, r => r.WriteState(kind, key, "carry", state.At, "carry", eventAtUtcMs: state.At));
                        }
                    }
                    foreach (var (_, item) in items)
                    {
                        if (item.Write != null) Write(item.Run, item.Write);
                        else if (runs.ContainsKey(item.Run)) RunRow(item.Run);
                    }
                });
            }
            Store.SetReadOnly(path, true);
            var check = SegmentChecker.Check(path);
            if (!check.Valid) throw new InvalidDataException($"{path}: {string.Join("; ", check.Errors)}");
        }
    }

    private static DateOnly MonthOf(long utcMs)
    {
        var dt = DateTimeOffset.FromUnixTimeMilliseconds(utcMs);
        return new DateOnly(dt.Year, dt.Month, 1);
    }
}
