using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

public enum SyncStage { Connecting, Comparing, Sending }

// Records counts what is new to the peer and is null when it does not say what it has. Bytes is all that went out.
public sealed record SyncProgress(string Peer, SyncStage Stage, double Fraction, long? Records, long Bytes, long BytesPerSecond);

// Outcome is that of the session, or "stopped" when the round was called off. Reached tells a peer that never answered
// from one that broke off. Sending is the part of the time in which segments went out.
public sealed record PeerResult(string Peer, string Outcome, bool Reached, string? Error, long? Records, long Bytes,
    long Milliseconds, long SendingMilliseconds);

// A scheduled mobile job owns one bounded outbound round instead of a resident listener.
public static class PeerSync
{
    public static async Task<PeerResult[]> Run(Instance instance, SyncConfig config, CancellationToken stop, Action<SyncProgress>? report = null)
    {
        if (config.Peers is not { Length: > 0 }) return [];
        var engine = new SyncEngine(instance);
        using var writer = new SegmentStreamWriter(instance.Store.Root, SyncSchema.Schema, SyncEngine.Collector.Identity);
        var results = new List<PeerResult>();
        foreach (var peer in config.Peers)
        {
            if (stop.IsCancellationRequested)
            {
                results.Add(new(peer, "stopped", false, null, 0, 0, 0, 0));
                break;
            }
            var session = new Session("initiator", peer);
            var round = engine.Connect(session, config, stop);
            if (report != null) await Watch(session, round, report).ConfigureAwait(false);
            await round.ConfigureAwait(false);
            session.Record(writer);
            var broken = session.Transfers.FirstOrDefault(t => t.Outcome is "failed" or "refused");
            var outcome = session.Outcome != "completed" ? stop.IsCancellationRequested ? "stopped" : session.Outcome
                : broken?.Outcome ?? (session.Refused != null ? "refused" : session.Outcome);
            results.Add(new(peer, outcome, session.Peer != null, session.Error ?? broken?.Reason ?? session.Refused,
                session.Uncounted ? null : session.Sent, session.BytesSent, session.EndedAtUtcMs - session.StartedAtUtcMs,
                session.SendingFrom is long from ? (session.SendingUntil ?? Environment.TickCount64) - from : 0));
            if (outcome == "stopped") break;
        }
        return [.. results];
    }

    // Looks on from outside at a steady pace, so the speed falls to zero when the network stalls.
    private static async Task Watch(Session session, Task round, Action<SyncProgress> report)
    {
        const long window = 1000;
        var samples = new Queue<(long At, long Bytes)>();
        do
        {
            var (now, bytes) = (Environment.TickCount64, session.BytesSent);
            samples.Enqueue((now, bytes));
            while (samples.Count > 2 && now - samples.Peek().At > window) samples.Dequeue();
            var (since, before) = samples.Peek();
            report(new(session.PeerEndpoint, session.Stage, session.Fraction, session.Uncounted ? null : session.Sending, bytes,
                now > since ? (bytes - before) * 1000 / (now - since) : 0));
        } while (await Task.WhenAny(round, Task.Delay(200)).ConfigureAwait(false) != round);
    }
}
