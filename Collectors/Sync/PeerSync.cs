using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

// A scheduled mobile job owns one bounded outbound round instead of a resident listener.
public static class PeerSync
{
    public static async Task<(int Completed, int Failed)> Run(Instance instance, SyncConfig config, CancellationToken stop)
    {
        if (config.Peers is not { Length: > 0 }) return (0, 0);
        var engine = new SyncEngine(instance);
        using var writer = new SegmentStreamWriter(instance.Store.Root, SyncSchema.Schema, SyncEngine.Collector.Version);
        var completed = 0;
        foreach (var peer in config.Peers)
        {
            stop.ThrowIfCancellationRequested();
            var session = await engine.Connect(peer, config, stop).ConfigureAwait(false);
            session.Record(writer);
            if (session.Outcome == "completed" && !session.Transfers.Any(t => t.Outcome is "failed" or "refused"))
                completed++;
        }
        return (completed, config.Peers.Length - completed);
    }
}
