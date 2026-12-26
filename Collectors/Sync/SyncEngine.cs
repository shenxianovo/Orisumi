using System.Net.Sockets;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

internal sealed class SyncEngine(Instance instance)
{
    internal static readonly Collector Collector = new("sync", typeof(SyncEngine).Assembly);
    private readonly HostIdentity host = HostIdentity.Read();
    private static long Micros() => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10;

    internal Task<Session> Connect(string endpoint, SyncConfig config, CancellationToken stop) =>
        Connect(new Session("initiator", endpoint), config, stop);

    internal Task<Session> Connect(Session session, SyncConfig config, CancellationToken stop) =>
        Task.Run(() => Run(session, null, config, stop));

    internal Task<Session> Respond(TcpClient socket, SyncConfig config, CancellationToken stop) =>
        Task.Run(() => Run(new Session("responder", socket.Client.RemoteEndPoint!.ToString()!), socket, config, stop));

    private Session Run(Session result, TcpClient? inbound, SyncConfig config, CancellationToken stop)
    {
        var initiator = inbound is null;
        var client = inbound ?? new TcpClient();
        FileStream? guard = null;
        using var cancel = stop.Register(client.Dispose);
        Wire? wire = null;
        try
        {
            client.ReceiveTimeout = client.SendTimeout = 60_000;
            client.NoDelay = true;
            if (!initiator) wire = new(client, result);
            var path = instance.Store.LockFile("sync.session");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            guard = TryLock(path);
            if (guard is null)
            {
                result.Outcome = "busy";
                wire?.Send(Tag.Error, new Fault("busy", "Session lock is held"), SyncJson.Default.Fault);
                return result;
            }
            if (initiator)
            {
                var address = SyncConfig.Address(result.PeerEndpoint, instance.SyncPort);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                client.ConnectAsync(address.Host, address.Port, timeout.Token).AsTask().GetAwaiter().GetResult();
                wire = new(client, result);
            }
            Exchange(wire!, result, initiator, config, stop);
        }
        catch (PeerError error)
        {
            result.Outcome = error.Outcome switch { "busy" => "busy", "refused" => "refused", _ => "failed" };
            if (result.Outcome != "busy") result.Error = error.Message;
        }
        catch (Exception error)
        {
            result.Outcome = error is Refusal ? "refused" : "failed";
            result.Error = error.Message;
            try { wire?.Send(Tag.Error, new Fault(result.Outcome, error.Message), SyncJson.Default.Fault); }
            catch (Exception sendError) when (sendError is IOException or SocketException or ObjectDisposedException) { }
        }
        finally
        {
            try { client.Dispose(); }
            finally { guard?.Dispose(); }
            result.EndedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        return result;
    }

    private static FileStream? TryLock(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33 or 35) { return null; }
    }

    private void Exchange(Wire wire, Session result, bool initiator, SyncConfig config, CancellationToken stop)
    {
        var json = SyncJson.Default;
        var database = instance.Store.ReadSegmentStreamId("facts", "sync") ?? "sync";
        var key = new DatabaseHost(host.Platform, host.HardwareUuid, host.MachineGuid)
            .DeviceKey(database);
        var hello = new Hello(Hello.CurrentProtocol, instance.Name, key, Collector.Identity, SegmentContract.Version);
        // The responder speaks first so a busy reply can close without unread client data.
        if (!initiator) wire.Send(Tag.Hello, hello, json.Hello);
        result.Peer = wire.Receive(Tag.Hello, json.Hello);
        if (initiator) wire.Send(Tag.Hello, hello, json.Hello);
        if (result.Peer.Protocol != hello.Protocol) throw new Refusal("Protocol mismatch");
        if (result.Peer.Contract != hello.Contract) throw new Refusal("Segment contract mismatch");
        if (result.Peer.Instance != hello.Instance) throw new Refusal("Instance mismatch");
        if (string.IsNullOrWhiteSpace(result.Peer.Identity)) throw new Refusal("Missing peer identity");
        result.Stage = SyncStage.Comparing;

        for (var i = 0; i < 5; i++)
        {
            if (initiator)
            {
                var t1 = Micros();
                wire.Send(Tag.Clock, new Clock(t1), json.Clock);
                var reply = wire.Receive(Tag.Clock, json.Clock);
                var t4 = Micros();
                if (reply.T1 != t1) throw new InvalidDataException("Unexpected clock reply");
                result.Samples.Add(new(t1, reply.T2, reply.T3, t4));
            }
            else
            {
                var request = wire.Receive(Tag.Clock, json.Clock);
                var t2 = Micros();
                wire.Send(Tag.Clock, new Clock(request.T1, t2, Micros()), json.Clock);
            }
        }
        var transfer = new PageTransfer(instance, host, wire, result, config, stop);
        if (initiator)
        {
            transfer.Fetch("pull");
            transfer.Offer("push");
            wire.Signal(Tag.End);
            wire.Expect(Tag.End);
        }
        else
        {
            transfer.Offer("pull");
            transfer.Fetch("push");
            wire.Expect(Tag.End);
            wire.Signal(Tag.End);
        }
    }
}
