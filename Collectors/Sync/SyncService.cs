using System.Net.Sockets;
using System.Text.Json;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

internal static class SyncService
{
    internal static async Task Watch(Instance instance, CancellationToken stop, TimeSpan? tickInterval = null)
    {
        var engine = new SyncEngine(instance);
        using var writer = new CaptureWriter(instance.Store.Root, SyncEngine.Collector);
        var writeLock = new object();
        var work = new List<Task>();
        Task outbound = Task.CompletedTask;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = lifetime.Token;
        TcpListener? listener = null;
        CancellationTokenSource? binding = null;
        string? previous = null;
        var config = new SyncConfig();
        DateTimeOffset? last = null;
        using var ticks = new PeriodicTimer(tickInterval ?? TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                for (var i = work.Count - 1; i >= 0; i--)
                    if (work[i].IsCompleted) { await work[i]; work.RemoveAt(i); }
                try
                {
                    var next = SyncConfig.Read(instance, out var contents);
                    if (previous != contents || (next.Listen is not null && listener is null))
                    {
                        binding?.Cancel();
                        listener?.Stop();
                        binding?.Dispose();
                        listener = null;
                        binding = null;
                        if (next.Listen is not null)
                        {
                            var replacement = next.Listener(instance.SyncPort);
                            replacement.Start();
                            listener = replacement;
                            binding = CancellationTokenSource.CreateLinkedTokenSource(token);
                            work.Add(Accept(listener, next.BytesPerSecond, binding.Token));
                        }
                        config = next;
                        previous = contents;
                    }
                }
                catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or SocketException)
                {
                    lock (writeLock) writer.RecordReadFailure(error, "config");
                }
                lock (writeLock) writer.Run((_, _) => true, failureScope: "sync");
                var now = DateTimeOffset.UtcNow;
                if (config.Peers is { Length: > 0 } peers && outbound.IsCompleted &&
                    (last is null || now - last >= TimeSpan.FromMinutes(30)))
                {
                    last = now;
                    outbound = Dial(peers, config.BytesPerSecond);
                    work.Add(outbound);
                }
            } while (await ticks.WaitForNextTickAsync(token));
        }
        finally
        {
            lifetime.Cancel();
            listener?.Stop();
            try { await Task.WhenAll(work); }
            finally { binding?.Dispose(); }
        }

        async Task Dial(string[] peers, long rate)
        {
            foreach (var peer in peers)
            {
                token.ThrowIfCancellationRequested();
                Record(await engine.Connect(peer, rate, token));
            }
        }

        async Task Accept(TcpListener server, long rate, CancellationToken bound)
        {
            var sessions = new List<Task>();
            try
            {
                while (!bound.IsCancellationRequested)
                {
                    TcpClient client;
                    // A peer that resets before the accept completes fails only that accept.
                    try { client = await server.AcceptTcpClientAsync(bound); }
                    catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionReset) { continue; }
                    sessions.RemoveAll(s => s.IsCompletedSuccessfully);
                    sessions.Add(Respond(client));
                }
            }
            catch (Exception error) when (bound.IsCancellationRequested && error is OperationCanceledException or SocketException or ObjectDisposedException) { }
            finally { await Task.WhenAll(sessions); }

            async Task Respond(TcpClient client) => Record(await engine.Respond(client, rate, token));
        }

        void Record(Session session)
        {
            lock (writeLock) session.Record(writer);
        }
    }

    internal static async Task<int> Now(Instance instance, string? peer, TextWriter output, CancellationToken stop)
    {
        try
        {
            var config = SyncConfig.Read(instance, out _);
            var engine = new SyncEngine(instance);
            var sessions = new List<Session>();
            foreach (var endpoint in peer is null ? config.Peers ?? [] : [peer])
                sessions.Add(await engine.Connect(endpoint, config.BytesPerSecond, stop));
            output.WriteLine(JsonSerializer.Serialize(sessions, SyncJson.Default.ListSession));
            return sessions.Any(s => s.Outcome != "completed" || s.Transfers.Any(t => t.Outcome == "failed")) ? 1 : 0;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or JsonException or UnauthorizedAccessException)
        {
            output.WriteLine(JsonSerializer.Serialize(new Fault("failed", error.Message), SyncJson.Default.Fault));
            return 1;
        }
    }
}
