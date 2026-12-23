using Android.Util;
using Orisumi.Collectors.Sync;

namespace Orisumi.Phone;

public sealed partial class PhoneApplication
{
    private readonly object syncLock = new();
    private CancellationTokenSource? syncing;

    protected override string? ReadConfig()
    {
        try
        {
            return string.Join(",", SyncConfig.Read(instance.Value, out _).Peers ?? []);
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
        catch (InvalidDataException) { return "请检查对端地址。"; }
        catch (Exception e) { Log.Error("Orisumi", e.ToString()); return "保存同步配置失败。"; }
    }

    public override void CancelSync()
    {
        lock (syncLock) syncing?.Cancel();
    }

    protected override string RunSync()
    {
        using var stop = new CancellationTokenSource();
        try
        {
            SyncConfig config;
            lock (syncLock)
            {
                if (syncing != null) return "正在同步。";
                config = SyncConfig.Read(instance.Value, out _);
                syncing = stop;
            }
            var (completed, failed) = PeerSync.Run(instance.Value, config, stop.Token).GetAwaiter().GetResult();
            if (stop.IsCancellationRequested) return "同步已停止。";
            if (failed > 0) return $"已完成 {completed} 台，失败 {failed} 台。请检查可信网络、地址和实例名。";
            return completed == 0 ? "同步已关闭。" : $"同步完成，共 {completed} 台设备。";
        }
        catch (OperationCanceledException) { return "同步已停止。"; }
        catch (Exception e) { Log.Error("Orisumi", e.ToString()); return "同步失败，请检查配置和网络。"; }
        finally { lock (syncLock) if (syncing == stop) syncing = null; }
    }
}
