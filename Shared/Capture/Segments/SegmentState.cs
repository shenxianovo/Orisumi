using Microsoft.Data.Sqlite;

namespace Orisumi.Capture.Segments;

internal readonly record struct FieldProvenance(long Run, long At, long Seq);

// An explicitly cleared field is present in Values with a null value. An unmentioned field has no entry.
public sealed record SegmentState(long Run, long At, IReadOnlyDictionary<string, object?> Values, IReadOnlySet<string> Unknown)
{
    internal IReadOnlyDictionary<string, FieldProvenance> Provenance { get; init; } =
        new Dictionary<string, FieldProvenance>();
}

internal static class StatePatch
{
    internal static SegmentState Clone(SegmentState state)
    {
        if (!state.Values.Values.Any(v => v is byte[])) return state;
        var values = new Dictionary<string, object?>(state.Values.Count);
        foreach (var (name, value) in state.Values)
            values[name] = value is byte[] bytes ? (byte[])bytes.Clone() : value;
        return state with { Values = values };
    }

    internal static SegmentState Apply(SegmentState? previous, long run, long at, long seq, IReadOnlyDictionary<string, object?> values,
        IEnumerable<string> unknown, IEnumerable<string> cleared)
    {
        var known = previous == null ? [] : new Dictionary<string, object?>(previous.Values);
        var missing = previous == null ? [] : new HashSet<string>(previous.Unknown);
        var provenance = previous == null ? [] : new Dictionary<string, FieldProvenance>(previous.Provenance);
        var mark = new FieldProvenance(run, at, seq);
        foreach (var (name, value) in values)
        {
            if (value == null) continue;
            // Clone BLOB buffers so subsequent caller reuse cannot mutate cached baselines.
            known[name] = value is byte[] bytes ? (byte[])bytes.Clone() : value;
            missing.Remove(name);
            provenance[name] = mark;
        }
        foreach (var name in unknown)
        {
            known.Remove(name);
            missing.Add(name);
            provenance[name] = mark;
        }
        foreach (var name in cleared)
        {
            known[name] = null;
            missing.Remove(name);
            provenance[name] = mark;
        }
        return new(run, at, known, missing) { Provenance = provenance };
    }

    internal static SegmentState RemoveFields(SegmentState state, IEnumerable<string> fields)
    {
        var remove = fields.ToHashSet();
        if (remove.Count == 0 || !remove.Any(state.Provenance.ContainsKey)) return state;
        var known = new Dictionary<string, object?>(state.Values);
        var missing = new HashSet<string>(state.Unknown);
        var provenance = new Dictionary<string, FieldProvenance>(state.Provenance);
        foreach (var name in remove)
        {
            known.Remove(name);
            missing.Remove(name);
            provenance.Remove(name);
        }
        return new(state.Run, state.At, known, missing) { Provenance = provenance };
    }

    internal static void Replay(SqliteConnection db, KindSpec kind, Dictionary<string, SegmentState> states, long afterSeq = 0)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {SegmentDb.Identifier(kind.Name)} WHERE seq > $seq ORDER BY seq";
        cmd.Parameters.AddWithValue("$seq", afterSeq);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var key = (string)r["key"];
            var op = (string)r["op"];
            if (op == "gone") { states.Remove(key); continue; }
            states.TryGetValue(key, out var previous);
            var values = new Dictionary<string, object?>();
            var unknown = SegmentDb.Names(r["unknown"] as string);
            var cleared = kind.HasCleared ? SegmentDb.Names(r["cleared"] as string) : [];
            foreach (var f in kind.Fields)
                if (r[f.Name] is var value && value != DBNull.Value) values.Add(f.Name, value);
            states[key] = Apply(previous, (long)r["run"], (long)r["at"], (long)r["seq"], values, unknown, cleared);
        }
    }
}
