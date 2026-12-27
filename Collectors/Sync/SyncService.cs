using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Schemas;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

internal static class SyncService
{
    internal static async Task Watch(Instance instance, CancellationToken stop, TimeSpan? tickInterval = null)
    {
        var engine = new SyncEngine(instance);
        using var writer = new SegmentStreamWriter(instance.Store.Root, SyncSchema.Schema, SyncEngine.Collector.Identity);
        var writeLock = new object();
        var work = new List<Task>();
        Task outbound = Task.CompletedTask;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = lifetime.Token;
        TcpListener? listener = null;
        CancellationTokenSource? binding = null;
        var config = new SyncConfig();
        DateTimeOffset? last = null;
        using var ticks = new PeriodicTimer(tickInterval ?? TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                for (var i = work.Count - 1; i >= 0; i--)
                    if (work[i].IsCompleted) { await work[i]; work.RemoveAt(i); }
                var configOk = true;
                try
                {
                    var next = SyncConfig.Read(instance);
                    var needRebind = next.Listen != config.Listen;
                    if (needRebind)
                    {
                        TcpListener? replacement = null;
                        if (next.Listen is not null)
                        {
                            replacement = next.Listener(instance.SyncPort);
                            replacement.Start();
                        }
                        binding?.Cancel();
                        listener?.Stop();
                        binding?.Dispose();
                        listener = replacement;
                        binding = null;
                    }
                    // Accept can complete synchronously for an already queued connection.
                    Volatile.Write(ref config, next);
                    if (needRebind && listener is not null)
                    {
                        binding = CancellationTokenSource.CreateLinkedTokenSource(token);
                        work.Add(Accept(listener, binding.Token));
                    }
                }
                catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or SocketException)
                {
                    configOk = false;
                    // Keep receiving on the last working binding without granting stale send permissions.
                    Volatile.Write(ref config, config with { Share = false });
                    var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    lock (writeLock) writer.Run(round => round.WriteCoverage("config", "read", at, at, "read_failed", error.Message), confirm: false);
                }
                if (configOk) lock (writeLock) writer.Run(_ => true, failureScope: "sync");
                var now = DateTimeOffset.UtcNow;
                if (config.Peers is { Length: > 0 } peers && outbound.IsCompleted &&
                    (last is null || now - last >= TimeSpan.FromMinutes(30)))
                {
                    last = now;
                    outbound = Dial(peers);
                    work.Add(outbound);
                }
            } while (await ticks.WaitForNextTickAsync(token));
        }
        finally
        {
            lifetime.Cancel();
            binding?.Cancel();
            listener?.Stop();
            try { await Task.WhenAll(work); }
            finally { binding?.Dispose(); }
        }

        async Task Dial(string[] peers)
        {
            foreach (var peer in peers)
            {
                token.ThrowIfCancellationRequested();
                // A long transfer to the previous peer may have spanned a configuration reload.
                var settings = Volatile.Read(ref config);
                if (settings.Peers?.Contains(peer) != true) continue;
                Record(await engine.Connect(peer, settings, token));
            }
        }

        async Task Accept(TcpListener server, CancellationToken bound)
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

            async Task Respond(TcpClient client) => Record(await engine.Respond(client, Volatile.Read(ref config), token));
        }

        void Record(Session session)
        {
            lock (writeLock) session.Record(writer);
        }
    }

    internal static async Task<int> Now(Instance instance, string? peer, TextWriter output, CancellationToken stop,
        bool wait = false, TimeSpan? waitTimeout = null)
    {
        try
        {
            var config = SyncConfig.Read(instance);
            SegmentContract.RequireCurrent(instance.Store);
            var engine = new SyncEngine(instance);
            var sessions = new List<Session>();
            foreach (var endpoint in peer is null ? config.Peers ?? [] : [peer])
            {
                var session = await engine.Connect(endpoint, config, stop);
                if (wait && session.Outcome == "busy")
                {
                    // Limit lock contention only. A transfer that gets through may run much longer.
                    var budget = waitTimeout ?? TimeSpan.FromSeconds(90);
                    var elapsed = Stopwatch.StartNew();
                    var interval = TimeSpan.FromMilliseconds(250);
                    while (session.Outcome == "busy")
                    {
                        var left = budget - elapsed.Elapsed;
                        if (left <= TimeSpan.Zero) break;
                        await Task.Delay(left < interval ? left : interval, stop);
                        if (elapsed.Elapsed >= budget) break;
                        session = await engine.Connect(endpoint, config, stop);
                    }
                }
                sessions.Add(session);
            }
            output.WriteLine(JsonSerializer.Serialize(sessions, SyncJson.Default.ListSession));
            return sessions.Any(s => s.Outcome != "completed" || s.Refused is not null ||
                s.Transfers.Any(t => t.Outcome is "failed" or "refused")) ? 1 : 0;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or JsonException or UnauthorizedAccessException)
        {
            output.WriteLine(JsonSerializer.Serialize(new Fault("failed", error.Message), SyncJson.Default.Fault));
            return 1;
        }
    }
}
