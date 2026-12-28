using Android.Util;
using Orisumi.Collectors.Sync;
using Orisumi.Capture.Segments;

namespace Orisumi.Phone;

public sealed partial class PhoneApplication
{
    private readonly object syncLock = new();
    private CancellationTokenSource? syncing;
    private long running, stopped;

    protected override string? ReadConfig()
    {
        try
        {
            return string.Join(",", SyncConfig.Read(instance.Value).Peers ?? []);
        }
        catch (Exception e) { Log.Error("Orisumi", e.ToString()); return null; }
    }

    // The phone only sends. The other devices hold gigabytes that nothing here can show.
    // Problems are named by the phone's words in Host/Shell/text.json.
    protected override string? WriteConfig(string peers)
    {
        try
        {
            var settings = new SyncConfig(Peers: peers.Split(',', StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray(), Sources: []);
            lock (syncLock)
            {
                settings.Save(instance.Value);
                syncing?.Cancel();
            }
            return null;
        }
        catch (InvalidDataException) { return "peers_invalid"; }
        catch (Exception e) { Log.Error("Orisumi", e.ToString()); return "not_saved"; }
    }

    // A round can be stopped before it has begun.
    protected override void CancelSync(long round)
    {
        lock (syncLock)
        {
            stopped = Math.Max(stopped, round);
            if (running <= round) syncing?.Cancel();
        }
    }

    protected override string? RunSync(long round)
    {
        using var stop = new CancellationTokenSource();
        try
        {
            SyncConfig config;
            lock (syncLock)
            {
                config = SyncConfig.Read(instance.Value);
                (syncing, running) = (stop, round);
                if (round <= stopped) stop.Cancel();
            }
            var peers = PeerSync.Run(instance.Value, config, stop.Token,
                p => ReportProgress(p.Peer, (int)p.Stage, p.Fraction, p.Records, p.Bytes, p.BytesPerSecond)).GetAwaiter().GetResult();
            foreach (var p in peers)
                ReportPeer(p.Peer, p.Outcome, p.Reached, p.ErrorCode, p.ErrorSource, p.Error,
                    p.Records, p.Bytes, p.Milliseconds, p.SendingMilliseconds);
            return null;
        }
        catch (MigrationRequiredException) { return "problem_migration"; }
        catch (Exception e) { Log.Error("Orisumi", e.ToString()); return "no_round"; }
        finally { lock (syncLock) syncing = null; }
    }
}
