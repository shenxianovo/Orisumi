using Orisumi.Capture.Hosting;
using Orisumi.Capture.Segments;
using Orisumi.Collectors.Sync;
using Orisumi.Core;

// No desktop host, scheduled dialing or local capture on the Viz server.
var instance = Instance.Open(Instance.ProductionRoot());
SegmentContract.RequireCurrent(instance.Store);
var config = SyncConfig.Read(instance);
if (config.Listen is null || config.Share || config.Peers is { Length: > 0 })
{
    Console.Error.WriteLine("The replica needs listen, share: false and no peers.");
    return 2;
}

var engine = new SyncEngine(instance);
// Also announce the files left on disk if the receiver stopped halfway through a session.
Directory.CreateDirectory(instance.Store.State);
File.Create(instance.Store.ReplicaUpdated).Dispose();
using var listener = config.Listener(instance.SyncPort);
listener.Start();
await CaptureLifetime.Run(async stop =>
{
    while (!stop.IsCancellationRequested)
    {
        using var client = await listener.AcceptTcpClientAsync(stop);
        var session = await engine.Respond(client, config, stop);
        // A failed session may already have installed some complete segments.
        if (session.Transfers.Any(t => t.Outcome is "created" or "replaced" or "superseded"))
            File.Create(instance.Store.ReplicaUpdated).Dispose();
        if (session.Error is not null)
        {
            var source = session.ErrorSource is null ? "" : $" {session.ErrorSource}";
            Console.Error.WriteLine($"Sync {session.Stage} {session.ErrorCode}{source}: {session.Error}");
        }
        var failures = 0;
        foreach (var transfer in session.Transfers.Where(t => t.Outcome is "failed" or "refused"))
        {
            failures++;
            Console.Error.WriteLine($"{transfer.Source} {transfer.Segment} {transfer.Outcome} {transfer.ReasonCode}: {transfer.Reason}");
        }
        Console.WriteLine($"Sync {session.Outcome}, {session.Transfers.Count} transfers, {failures} failed or refused, {session.BytesReceived} bytes received.");
    }
}, CancellationToken.None);
return 0;
