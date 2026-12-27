using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;

namespace Orisumi.Capture.Segments;

public sealed record SnapshotState(IReadOnlyDictionary<string, object?> Values,
    IReadOnlyCollection<string>? Unknown = null, IReadOnlyCollection<string>? Cleared = null);

public sealed class SegmentRound
{
    private readonly SqliteCommand cmd;
    private readonly IReadOnlyDictionary<string, KindSpec> kinds;
    private readonly Dictionary<string, Dictionary<string, SegmentState>> baseline;
    private readonly HashSet<(long Run, string Channel)> unavailableChannels;
    private readonly HashSet<(long Run, string Channel)> pendingUnavailable;
    private readonly bool requireKeyInScope;
    private readonly bool defaultEventTimeToObservation;
    private readonly Dictionary<(string Kind, string Key), SegmentState?> changes = [];
    private long sequence;
    private long? seqMin, seqMax, observedMin, observedMax, eventMin, eventMax;

    internal SegmentRound(SqliteCommand cmd, IReadOnlyDictionary<string, KindSpec> kinds, long run, long lastSeq,
        string source, string collectorIdentity, Func<long> clock,
        Dictionary<string, Dictionary<string, SegmentState>> baseline,
        HashSet<(long Run, string Channel)>? unavailableChannels = null, bool requireKeyInScope = false, bool defaultEventTimeToObservation = false)
    {
        Source = source;
        CollectorIdentity = collectorIdentity;
        Clock = clock;
        this.cmd = cmd;
        this.kinds = kinds;
        this.baseline = baseline;
        this.unavailableChannels = unavailableChannels ?? [];
        pendingUnavailable = [.. this.unavailableChannels];
        this.requireKeyInScope = requireKeyInScope;
        this.defaultEventTimeToObservation = defaultEventTimeToObservation;
        RunId = run;
        sequence = lastSeq;
    }

    internal string Source { get; }
    private string CollectorIdentity { get; }
    internal Func<long> Clock { get; }
    private HashSet<string>? diagnostics;

    // The in-memory set lasts only for this transaction. The durable index rolls over with the cursor.
    public bool FirstDiagnostic(string fp) => (diagnostics ??= []).Add(fp) &&
        cmd.Execute("INSERT INTO _progress VALUES($p0,'true') ON CONFLICT(scope) DO NOTHING",
            $"drift:{CollectorIdentity}:{fp}") == 1;

    public long RunId { get; }
    internal long? LastWritten => seqMax;
    internal bool ConfirmSuppressed { get; private set; }
    public void SuppressConfirm() => ConfirmSuppressed = true;
    public long NextSeq() => checked(++sequence);

    private long Row(long observed, long? eventTime)
    {
        var seq = NextSeq();
        seqMin ??= seq;
        seqMax = seq;
        observedMin = Math.Min(observedMin ?? observed, observed);
        observedMax = Math.Max(observedMax ?? observed, observed);
        if (defaultEventTimeToObservation) eventTime ??= observed;
        if (eventTime is long at)
        {
            eventMin = Math.Min(eventMin ?? at, at);
            eventMax = Math.Max(eventMax ?? at, at);
        }
        return seq;
    }

    private KindSpec Kind(string name, KindShape shape) =>
        kinds.TryGetValue(name, out var spec) && spec.Shape == shape ? spec :
            throw new ArgumentException($"Unknown {shape} kind: {name}");

    private SegmentState? Previous(string kind, string key) => changes.TryGetValue((kind, key), out var state)
        ? state : baseline[kind].GetValueOrDefault(key);

    public SegmentState? GetState(string kind, string key)
    {
        Kind(kind, KindShape.State);
        return Previous(kind, key) is { } state ? StatePatch.Clone(state) : null;
    }

    public IReadOnlyDictionary<string, SegmentState> GetStates(string kind, Func<string, bool>? keyInScope = null)
    {
        Kind(kind, KindShape.State);
        var states = new Dictionary<string, SegmentState>();
        foreach (var (key, state) in baseline[kind])
            if (keyInScope == null || keyInScope(key)) states[key] = StatePatch.Clone(state);
        foreach (var ((name, key), state) in changes)
        {
            if (name != kind || keyInScope != null && !keyInScope(key)) continue;
            if (state == null) states.Remove(key);
            else states[key] = StatePatch.Clone(state);
        }
        return states;
    }

    public long WriteState(string kind, string key, string op, long atUtcMs, string? via,
        IReadOnlyDictionary<string, object?>? values = null, IEnumerable<string>? unknownFields = null,
        IEnumerable<string>? clearedFields = null, long? obsSeq = null, long? eventAtUtcMs = null)
    {
        var spec = Kind(kind, KindShape.State);
        values ??= new Dictionary<string, object?>();
        var unknown = unknownFields?.ToHashSet() ?? [];
        var cleared = clearedFields?.ToHashSet() ?? [];
        var mentioned = values.Where(p => p.Value != null).Select(p => p.Key).ToHashSet();
        if (unknown.Overlaps(cleared) || mentioned.Overlaps(unknown) || mentioned.Overlaps(cleared) ||
            (cleared.Count > 0 && !spec.HasCleared))
            throw new ArgumentException($"Conflicting unknown/cleared fields in {kind}");
        mentioned.UnionWith(unknown);
        mentioned.UnionWith(cleared);
        var fieldsByName = spec.Fields.ToDictionary(f => f.Name);
        if (!mentioned.IsSubsetOf(fieldsByName.Keys) || !values.Keys.All(fieldsByName.ContainsKey))
            throw new ArgumentException($"Undeclared field in {kind}");
        if (cleared.Any(name => fieldsByName[name].IsText))
            throw new ArgumentException($"TEXT field cannot use cleared in {kind}");
        if (op is "set" or "carry") spec.ValidateTogether(mentioned.Contains);

        var seq = Row(atUtcMs, eventAtUtcMs);
        var row = new List<object?> { seq, obsSeq ?? seq, RunId, atUtcMs, via, key, op, List(unknown) };
        if (spec.HasCleared) row.Add(List(cleared));
        row.AddRange(spec.Fields.Select(f => values.GetValueOrDefault(f.Name)));
        cmd.InsertRow(SegmentDb.Identifier(kind), row.ToArray());
        if (op == "gone")
        {
            changes[(kind, key)] = null;
        }
        else
        {
            // Do not cache fields written while their channel is unavailable, so post-recovery snapshots still emit fresh initial values.
            bool IsActive(string name) => string.IsNullOrEmpty(fieldsByName[name].Channel) ||
                !pendingUnavailable.Contains((RunId, fieldsByName[name].Channel));
            var activeValues = values.Where(p => p.Value != null && IsActive(p.Key)).ToDictionary(p => p.Key, p => p.Value);
            var activeUnknown = unknown.Where(IsActive);
            var activeCleared = cleared.Where(IsActive);
            changes[(kind, key)] = StatePatch.Apply(Previous(kind, key), RunId, atUtcMs, seq,
                activeValues, activeUnknown, activeCleared, spec.Observation == ObservationKind.Sampled);
        }
        return seq;

        static string? List(HashSet<string> names) => names.Count == 0 ? null : string.Join(',', names.Order(StringComparer.Ordinal));
    }

    public void ConfirmField(string kind, string key, string field, long? requestedAt, long observedAt)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(observedAt);
        if (Kind(kind, KindShape.State).Observation != ObservationKind.Sampled || Previous(kind, key) is not { } state ||
            !state.Provenance.TryGetValue(field, out var origin))
            throw new ArgumentException($"Missing sampled value: {kind}.{field} ({key})");
        var confirmation = new FieldObservation(requestedAt, observedAt, RunId);
        if (confirmation.Order.CompareTo(origin.Latest.Order) < 0) return;
        SaveConfirmation(origin.Seq, field, confirmation, inherited: false);
        changes[(kind, key)] = state.Confirmed(field, confirmation);
    }

    internal void SaveConfirmation(long valueSeq, string field, FieldObservation confirmation, bool inherited)
    {
        cmd.Execute("""
            INSERT INTO _confirmed(value_seq,field,requested_at,observed_at,confirmed_run,inherited) VALUES($p0,$p1,$p2,$p3,$p4,$p5)
            ON CONFLICT(value_seq,field) DO UPDATE SET requested_at=excluded.requested_at,
                observed_at=excluded.observed_at, confirmed_run=excluded.confirmed_run, inherited=excluded.inherited
            WHERE (coalesce(excluded.requested_at,excluded.observed_at),excluded.observed_at)
               >= (coalesce(requested_at,observed_at),observed_at)
            """, valueSeq, field, confirmation.RequestedAt, confirmation.ObservedAt, confirmation.Run, inherited);
        var at = confirmation.ObservedAt;
        observedMin = Math.Min(observedMin ?? at, at);
        observedMax = Math.Max(observedMax ?? at, at);
    }

    public long WriteEvent(string kind, long atUtcMs, IReadOnlyDictionary<string, object?> values, string? via = null, long? eventAtUtcMs = null)
    {
        var spec = Kind(kind, KindShape.Event);
        if (values.Keys.Except(spec.Fields.Select(f => f.Name)).Any()) throw new ArgumentException($"Undeclared field in {kind}");
        spec.ValidateTogether(name => values.GetValueOrDefault(name) != null);
        var seq = Row(atUtcMs, eventAtUtcMs);
        var row = new List<object?> { seq, RunId, atUtcMs };
        if (!spec.MinimalEnvelope) row.Add(via);
        row.AddRange(spec.Fields.Select(f => values.GetValueOrDefault(f.Name)));
        cmd.InsertRow(SegmentDb.Identifier(kind), row.ToArray());
        return seq;
    }

    public long WriteChannel(long atUtcMs, string name, int? available = null, string? mode = null, string? reason = null)
    {
        var seq = Row(atUtcMs, null);
        cmd.InsertRow("channel", seq, RunId, atUtcMs, name, available, mode, reason);
        // Channel outage breaks the observation chain for dependent fields in this run, so subsequent
        // post-recovery snapshots re-emit initial values and rollover will not carry stale pre-outage values.
        if (available == 1) pendingUnavailable.Remove((RunId, name));
        else if (available == 0)
        {
            pendingUnavailable.Add((RunId, name));
            foreach (var (kindName, spec) in kinds)
            {
                if (spec.Shape != KindShape.State || !baseline.TryGetValue(kindName, out var states)) continue;
                var affected = spec.Fields.Where(f => f.Channel == name).Select(f => f.Name).ToArray();
                if (affected.Length == 0) continue;
                var keys = states.Keys
                    .Concat(changes.Keys.Where(k => k.Kind == kindName).Select(k => k.Key))
                    .ToHashSet();
                foreach (var key in keys)
                {
                    var prev = Previous(kindName, key);
                    if (prev == null) continue;
                    var drop = affected.Where(f => prev.Provenance.TryGetValue(f, out var p) && p.Run == RunId).ToArray();
                    if (drop.Length > 0) changes[(kindName, key)] = StatePatch.RemoveFields(prev, drop);
                }
            }
        }
        return seq;
    }

    public long WriteCoverage(string scope, string mode, long startAtUtcMs, long? endAtUtcMs, string evidence, string? detail = null)
    {
        var seq = Row(startAtUtcMs, startAtUtcMs);
        if (endAtUtcMs is long end) eventMax = Math.Max(eventMax!.Value, end);
        cmd.InsertRow("_coverage", seq, RunId, scope, mode, startAtUtcMs, endAtUtcMs, evidence, detail);
        return seq;
    }

    public void SetProgress(string scope, string valueJson) =>
        cmd.Execute("INSERT INTO _progress VALUES($p0,$p1) ON CONFLICT(scope) DO UPDATE SET value_json=excluded.value_json", scope, valueJson);
    public string? GetProgress(string scope) => cmd.Scalar("SELECT value_json FROM _progress WHERE scope=$p0", scope) as string;

    internal SqliteCommand CreateCommand()
    {
        var query = cmd.Connection!.CreateCommand();
        query.Transaction = cmd.Transaction;
        return query;
    }

    public IReadOnlyDictionary<string, string> GetProgressByPrefix(string prefix)
    {
        using var query = CreateCommand();
        query.CommandText = "SELECT scope, value_json FROM _progress";
        // SQLite BINARY compares UTF-8. Advance the last scalar < U+10FFFF (carrying over trailing U+10FFFF).
        if (PrefixUpperBound(prefix) is { } upper)
        {
            query.CommandText += " WHERE scope >= $p0 AND scope < $p1";
            query.Parameters.AddWithValue("$p0", prefix);
            query.Parameters.AddWithValue("$p1", upper);
        }
        else if (prefix.Length > 0)
        {
            query.CommandText += " WHERE scope >= $p0";
            query.Parameters.AddWithValue("$p0", prefix);
        }
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            var key = rows.GetString(0);
            if (key.StartsWith(prefix, StringComparison.Ordinal)) result.Add(key, rows.GetString(1));
        }
        return result;
    }

    private static string? PrefixUpperBound(string prefix)
    {
        var end = prefix.Length;
        while (end > 0)
        {
            if (System.Text.Rune.DecodeLastFromUtf16(prefix.AsSpan(0, end), out var rune, out var len) != System.Buffers.OperationStatus.Done)
                return null;
            end -= len;
            if (rune.Value < 0x10FFFF)
            {
                var next = new System.Text.Rune(rune.Value == 0xD7FF ? 0xE000 : rune.Value + 1);
                return prefix[..end] + next;
            }
        }
        return null;
    }

    public long? ReconcileSnapshot(string kind, string scope, long atUtcMs,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> currentSnapshot, string via = "snapshot",
        Func<string, bool>? keyInScope = null, bool reuseAcrossRuns = false, long? obsSeq = null, bool writeCoverage = true) =>
        ReconcileSnapshot(kind, scope, atUtcMs,
            currentSnapshot.ToDictionary(p => p.Key, p => new SnapshotState(p.Value)), via, keyInScope, reuseAcrossRuns, obsSeq, writeCoverage);

    public long? ReconcileSnapshot(string kind, string scope, long atUtcMs,
        IReadOnlyDictionary<string, SnapshotState> currentSnapshot, string via = "snapshot",
        Func<string, bool>? keyInScope = null, bool reuseAcrossRuns = false, long? obsSeq = null, bool writeCoverage = true)
    {
        if (requireKeyInScope && keyInScope == null)
            throw new ArgumentException($"Multi-writer stream requires keyInScope for ReconcileSnapshot on {kind}");
        var spec = Kind(kind, KindShape.State);
        var fieldsByName = spec.Fields.ToDictionary(f => f.Name);
        var keys = baseline[kind].Keys.Concat(changes.Keys.Where(k => k.Kind == kind).Select(k => k.Key))
            .Where(k => keyInScope == null || keyInScope(k)).ToHashSet();
        long? obs = obsSeq;
        foreach (var (key, item) in currentSnapshot)
        {
            if (keyInScope != null && !keyInScope(key))
                throw new ArgumentException($"Snapshot key outside scope in {kind}: {key}");
            keys.Remove(key);
            var unknown = item.Unknown?.ToHashSet() ?? [];
            var cleared = item.Cleared?.ToHashSet() ?? [];
            var present = item.Values.Where(p => p.Value != null).ToDictionary(p => p.Key, p => p.Value);
            if (unknown.Overlaps(cleared) || present.Keys.Any(unknown.Contains) || present.Keys.Any(cleared.Contains) ||
                (cleared.Count > 0 && !spec.HasCleared))
                throw new ArgumentException($"Conflicting unknown/cleared fields in {kind}");
            var allMentioned = present.Keys.Concat(unknown).Concat(cleared).ToHashSet();
            if (!allMentioned.IsSubsetOf(fieldsByName.Keys) || !item.Values.Keys.All(fieldsByName.ContainsKey))
                throw new ArgumentException($"Undeclared field in {kind}");
            if (cleared.Any(name => fieldsByName[name].IsText))
                throw new ArgumentException($"TEXT field cannot use cleared in {kind}");
            // Validate together groups on the snapshot observation itself, independent of whether values changed.
            spec.ValidateTogether(allMentioned.Contains);

            var old = Previous(kind, key);
            var diffValues = new Dictionary<string, object?>();
            var diffUnknown = new HashSet<string>();
            var diffCleared = new HashSet<string>();
            foreach (var (name, value) in present)
                if (!SameField(old, name, value, false, false)) diffValues[name] = value;
            foreach (var name in unknown)
                if (!SameField(old, name, null, true, false)) diffUnknown.Add(name);
            foreach (var name in cleared)
                if (!SameField(old, name, null, false, true)) diffCleared.Add(name);

            if (old != null && diffValues.Count == 0 && diffUnknown.Count == 0 && diffCleared.Count == 0 &&
                (reuseAcrossRuns || old.Run == RunId || allMentioned.Count > 0))
                continue;

            foreach (var group in spec.Groups)
            {
                if (!group.Any(f => diffValues.ContainsKey(f.Name) || diffUnknown.Contains(f.Name) || diffCleared.Contains(f.Name)))
                    continue;
                foreach (var f in group)
                {
                    if (unknown.Contains(f.Name)) diffUnknown.Add(f.Name);
                    else if (cleared.Contains(f.Name)) diffCleared.Add(f.Name);
                    else if (present.TryGetValue(f.Name, out var v)) diffValues[f.Name] = v;
                }
            }
            var seq = WriteState(kind, key, "set", atUtcMs, via, diffValues, diffUnknown, diffCleared, obsSeq: obs);
            obs ??= seq;
        }
        foreach (var key in keys.Where(key => Previous(kind, key) != null))
        {
            var seq = WriteState(kind, key, "gone", atUtcMs, via, obsSeq: obs);
            obs ??= seq;
        }
        if (writeCoverage) WriteCoverage(scope, "snapshot", atUtcMs, atUtcMs, "complete");
        return obs;

        bool SameField(SegmentState? old, string field, object? value, bool isUnknown, bool isCleared)
        {
            if (old == null || !old.Provenance.TryGetValue(field, out var prov)) return false;
            if (!reuseAcrossRuns && prov.Run != RunId) return false;
            if (isUnknown) return old.Unknown.Contains(field);
            if (isCleared) return old.Values.TryGetValue(field, out var v) && v == null;
            return old.Values.TryGetValue(field, out var prior) && prior != null && EqualValue(prior, value);
        }
    }

    private static bool EqualValue(object? a, object? b) => (a, b) switch
    {
        (byte[] left, byte[] right) => left.AsSpan().SequenceEqual(right),
        (sbyte or byte or short or ushort or int or uint or long or ulong or bool,
         sbyte or byte or short or ushort or int or uint or long or ulong or bool) => Convert.ToDecimal(a) == Convert.ToDecimal(b),
        (float or double, float or double) => SameDouble(Convert.ToDouble(a), Convert.ToDouble(b)),
        (float or double, sbyte or byte or short or ushort or int or uint or long or ulong) =>
            ExactFloatInt(Convert.ToDouble(a), Convert.ToDecimal(b)),
        (sbyte or byte or short or ushort or int or uint or long or ulong, float or double) =>
            ExactFloatInt(Convert.ToDouble(b), Convert.ToDecimal(a)),
        _ => Equals(a, b)
    };

    private static bool SameDouble(double x, double y) => x == y || (double.IsNaN(x) && double.IsNaN(y));
    // Exact numeric comparison so integers beyond 2^53 (e.g. 9007199254740993L) never alias rounded doubles.
    private static bool ExactFloatInt(double x, decimal y) =>
        double.IsFinite(x) && Math.Truncate(x) == x && Math.Abs(x) <= 7.9e28 && (decimal)x == y;

    internal void SaveBounds()
    {
        if (!observedMin.HasValue) return;
        cmd.Execute("""
            UPDATE _segment SET seq_min=coalesce(seq_min,$p0), seq_max=coalesce($p1,seq_max),
              observed_time_min=min(coalesce(observed_time_min,$p2),$p2), observed_time_max=max(coalesce(observed_time_max,$p3),$p3),
              event_time_min=coalesce(min(event_time_min,$p4),event_time_min,$p4),
              event_time_max=coalesce(max(event_time_max,$p5),event_time_max,$p5)
            """, seqMin, seqMax, observedMin, observedMax, eventMin, eventMax);
    }

    internal void Publish()
    {
        foreach (var ((kind, key), state) in changes)
            if (state == null) baseline[kind].Remove(key);
            else baseline[kind][key] = state;
        unavailableChannels.Clear();
        unavailableChannels.UnionWith(pendingUnavailable);
    }
}
