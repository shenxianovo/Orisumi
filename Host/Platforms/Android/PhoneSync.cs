using Android.Util;
using Orisumi.Collectors.Sync;
using Orisumi.Capture.Segments;

namespace Orisumi.Phone;

public sealed partial class PhoneApplication
{
    private readonly object syncLock = new();
    private CancellationTokenSource? syncing;

    protected override string? ReadConfig()
    {
        try
        {
            return string.Join(",", SyncConfig.Read(instance.Value).Peers ?? []);
        }
        catch (Exception e) { Log.Error("Orisumi", e.ToString()); return null; }
    }

    // The phone only sends. The other devices hold gigabytes that nothing here can show.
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
        catch (InvalidDataException) { return "地址格式不对。只填名称或 IP，不带 http://。"; }
        catch (Exception e) { Log.Error("Orisumi", e.ToString()); return "没有保存成功，请检查手机的剩余空间。"; }
    }

    public override void CancelSync()
    {
        lock (syncLock) syncing?.Cancel();
    }

    protected override string? RunSync()
    {
        using var stop = new CancellationTokenSource();
        try
        {
            SyncConfig config;
            lock (syncLock)
            {
                config = SyncConfig.Read(instance.Value);
                syncing = stop;
            }
            var peers = PeerSync.Run(instance.Value, config, stop.Token,
                p => ReportProgress(p.Peer, (int)p.Stage, p.Fraction, p.Records ?? -1, p.Bytes, p.BytesPerSecond)).GetAwaiter().GetResult();
            foreach (var p in peers)
                ReportPeer(p.Peer, p.Outcome, p.Reached, p.Error, p.Records ?? -1, p.Bytes, p.Milliseconds, p.SendingMilliseconds);
            return null;
        }
        catch (MigrationRequiredException) { return "请先迁移手机上的旧数据，再开启同步。"; }
        catch (Exception e) { Log.Error("Orisumi", e.ToString()); return "请检查同步设置和手机的剩余空间。"; }
        finally { lock (syncLock) syncing = null; }
    }
}
