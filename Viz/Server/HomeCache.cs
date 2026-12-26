using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;
using Orisumi.Core;

namespace Orisumi.Viz;

// Only the receive-only site has a stable interval between updates. The local dev server reads a live store.
internal sealed class HomeCache(Store store, Queries queries, TimeProvider clock, ILogger<HomeCache> log) : BackgroundService
{
    private readonly record struct Version(DateTime Received, DateOnly Today, int Generation);
    private Version? last;

    private Version? Current()
    {
        var marker = new FileInfo(store.ReplicaUpdated);
        return marker.Exists ? new(marker.LastWriteTimeUtc,
            DateOnly.FromDateTime(clock.GetLocalNow().DateTime.AddHours(-6)), queries.Generation) : null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var ticks = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            await Update(stoppingToken);
        } while (await ticks.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task Update(CancellationToken stop)
    {
        var next = Current();
        if (next == last) return;
        // Without a receiver publishing changes the site can only use time-limited entries.
        if (next is not { } version)
        {
            queries.Publish(Queries.NewCache(), queries.Generation);
            last = null;
            return;
        }
        var watch = Stopwatch.StartNew();
        MemoryCache? pending = Queries.NewCache();
        try
        {
            await Prepare(pending, version.Today, stop);
            if (version != Current() || !queries.Publish(pending, version.Generation)) return;
            pending = null;
            last = next;
            log.LogInformation("Home ready for {Date} in {Elapsed} ms", version.Today, watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested || version.Generation != queries.Generation) { }
        catch (Exception e)
        {
            // A failed projection must not keep serving yesterday's replica. Use ordinary demand reads.
            if (version == Current() && queries.Publish(Queries.NewCache(), version.Generation)) last = version;
            log.LogWarning(e, "Could not prepare the home page");
        }
        finally
        {
            pending?.Dispose();
        }
    }

    private async Task Prepare(MemoryCache pending, DateOnly today, CancellationToken stop)
    {
        // Use exactly the same validated requests, parameter keys, workers and size budget as the page.
        async Task<ArraySegment<byte>> Load(string name, bool past = false, Dictionary<string, string>? names = null)
        {
            stop.ThrowIfCancellationRequested();
            var parameters = new Dictionary<string, StringValues> { ["time-zone"] = clock.LocalTimeZone.Id };
            if (name != "inventory")
            {
                parameters["from"] = (past ? today.AddDays(-29) : today).ToString("O");
                parameters["to"] = (past ? today.AddDays(-1) : today).ToString("O");
            }
            if (!past && name == "activity") parameters["detail"] = "1";
            var read = new ReadRequest(name, new QueryCollection(parameters));
            if (name == "activity") read.Names = names ?? [];
            return await queries.Read(read, pending);
        }

        // Leave worker slots for interactive reads while the next snapshot is being prepared.
        foreach (var name in new[] { "activity", "messages", "sites", "nights", "tracks", "pulse", "measures", "inventory" })
            await Load(name);
        var history = await Load("activity", past: true);
        foreach (var name in new[] { "messages", "sites", "nights", "tracks" })
            await Load(name, past: true);

        // Polls after the ranking arrives carry its application names, unlike the initial visit.
        using var document = JsonDocument.Parse(history.AsMemory());
        var aliases = document.RootElement.GetProperty("names").Deserialize<Dictionary<string, string>>()!;
        if (aliases.Count > 0) await Load("activity", names: aliases);
    }
}
