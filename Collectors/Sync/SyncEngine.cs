using System.Net.Sockets;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

internal sealed class SyncEngine(Instance instance, HostIdentity? identity = null)
{
    internal static readonly Collector Collector = new("sync", typeof(SyncEngine).Assembly);
    private readonly HostIdentity host = identity ?? HostIdentity.Read();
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
        Fault? fault = null;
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
                fault = new("busy", "session_busy", "Session lock is held");
                Report(fault);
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
            fault = Exchange(wire!, result, initiator, config, stop);
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            result.Outcome = "stopped";
        }
        catch (PeerError error)
        {
            fault = error.Fault;
        }
        catch (Exception error)
        {
            fault = error is TransferError transfer ? transfer.Fault : Fault.From(error);
            Report(fault);
        }
        finally
        {
            try { client.Dispose(); }
            finally { guard?.Dispose(); }
            if (fault is not null)
                (result.Outcome, result.ErrorCode, result.ErrorSource, result.Error) =
                    (fault.Outcome, fault.Code, fault.Source, fault.Message);
            result.EndedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        return result;

        void Report(Fault problem)
        {
            try { wire?.Send(Tag.Error, problem, SyncJson.Default.Fault); }
            catch (Exception sendError) when (sendError is IOException or SocketException or ObjectDisposedException) { }
        }
    }

    private static FileStream? TryLock(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33 or 35) { return null; }
    }

    private Fault? Exchange(Wire wire, Session result, bool initiator, SyncConfig config, CancellationToken stop)
    {
        var json = SyncJson.Default;
        var streamId = instance.Store.ReadSegmentStreamId("facts", "sync");
        var key = new DatabaseHost(host.Platform, host.HardwareUuid, host.MachineGuid)
            .TryDeviceKey(streamId);
        var hello = new Hello(Hello.CurrentProtocol, instance.Name, key, Collector.Identity, SegmentContract.Version);
        // The responder speaks first so a busy reply can close without unread client data.
        if (!initiator) wire.Send(Tag.Hello, hello, json.Hello);
        result.Peer = wire.Receive(Tag.Hello, json.Hello);
        if (initiator) wire.Send(Tag.Hello, hello, json.Hello);
        if (result.Peer.Protocol != hello.Protocol) throw new Refusal("protocol_mismatch", "Protocol mismatch");
        if (result.Peer.Contract != hello.Contract) throw new Refusal("contract_mismatch", "Segment contract mismatch");
        if (result.Peer.Instance != hello.Instance) throw new Refusal("instance_mismatch", "Instance mismatch");
        if (string.IsNullOrWhiteSpace(result.Peer.Identity)) throw new Refusal("missing_peer_identity", "Missing peer identity");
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
        var failed = result.Transfers.FirstOrDefault(t => t.Outcome == "failed");
        return failed is null ? transfer.FirstRefusal : new Fault("failed", failed.ReasonCode!, failed.Reason!, failed.Source);
    }
}
