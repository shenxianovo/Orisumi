using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;

namespace Orisumi.Capture.Segments;

public sealed record StreamChannel(long Seq, long Run, long At, string Name, int? Available, string? Mode, string? Reason)
{
    internal static IEnumerable<StreamChannel> Read(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT seq,run,at,name,available,mode,reason FROM channel ORDER BY seq";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            yield return new(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), (int?)r.Number(4), r.Text(5), r.Text(6));
    }
}

internal sealed class ChannelHistory
{
    private readonly Dictionary<(long Run, string Name), List<StreamChannel>> groups = [];
    internal IReadOnlyDictionary<(long Run, string Name), List<StreamChannel>> Groups => groups;

    internal void Append(SqliteConnection db)
    {
        foreach (var row in StreamChannel.Read(db))
        {
            var key = (row.Run, row.Name);
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
            list.Add(row);
        }
    }

    // A field sampled while unavailable or before a later outage stays invalid after recovery.
    internal bool Invalidates(FieldProvenance field, string channel)
    {
        if (channel.Length == 0 || !groups.TryGetValue((field.Run, channel), out var list)) return false;
        int? lastBefore = null;
        foreach (var row in list)
        {
            if (row.Available == null) continue;
            if (row.Seq <= field.Seq) lastBefore = row.Available;
            else if (row.Available == 0) return true;
        }
        return lastBefore == 0;
    }

    internal void Apply(Dictionary<string, SegmentState> states, IEnumerable<FieldSpec> fields)
    {
        if (groups.Count == 0 || states.Count == 0) return;
        var dependent = fields.Where(f => f.Channel.Length > 0).ToArray();
        if (dependent.Length == 0) return;
        foreach (var (key, state) in states)
        {
            var drop = dependent.Where(f => state.Provenance.TryGetValue(f.Name, out var p) && Invalidates(p, f.Channel))
                .Select(f => f.Name).ToArray();
            if (drop.Length > 0) states[key] = StatePatch.RemoveFields(state, drop);
        }
    }
}
