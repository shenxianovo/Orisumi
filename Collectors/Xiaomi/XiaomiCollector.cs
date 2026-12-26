using System.Text.Json;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Collectors.Xiaomi;

internal sealed record Revision(long? Updated, string Hash);
internal sealed record RevisionHour(long Hour, Dictionary<string, Revision> Seen);
internal sealed record Cursor(long From, long Through, long Reconciled);

internal static class XiaomiCollector
{
    internal static readonly Collector Collector = new("xiaomi", typeof(XiaomiCollector).Assembly);
    private const long Day = 86400;
    private const long FitnessBlock = 2 * 3600;
    internal static DateTimeOffset Midnight(DateTimeOffset now) =>
        new(now.ToOffset(TimeSpan.FromHours(8)).Date, TimeSpan.FromHours(8));

    internal static async Task Watch(Store store, CancellationToken stop)
    {
        var settings = JsonSerializer.Deserialize(File.ReadAllBytes(store.XiaomiConfig), XiaomiJson.Default.Settings);
        if (settings == null || settings.From == default) throw new InvalidDataException("xiaomi.json 缺少 from。");
        var from = new DateTimeOffset(settings.From.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).ToUnixTimeSeconds();
        using var client = Cloud.Client();
        using var writer = new SegmentStreamWriter(store.Root, XiaomiSchema.Schema, Collector.Identity);
        bool? available = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var session = await Keychain.Read(store, stop);
                    var cloud = new Cloud(client, session);
                    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    foreach (var metric in DriftSchemas.XiaomiMetrics)
                    {
                        stop.ThrowIfCancellationRequested();
                        if (await Pull(writer, session.Account, metric, from, now, cloud.Fetch, stop)) Channel(true);
                    }
                }
                catch (LoginRequired e)
                {
                    writer.RecordReadFailure(e, "auth");
                    Channel(false);
                }
                await Task.Delay(TimeSpan.FromMinutes(3), stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e) { writer.Stop(e); throw; }

        void Channel(bool connected)
        {
            if (connected == available) return;
            writer.Run(r => r.WriteChannel(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "auth", connected ? 1 : 0,
                reason: connected ? null : "xiaomi login"), confirm: false);
            available = connected;
        }
    }

    internal static async Task<bool> Pull(SegmentStreamWriter writer, string account, string metric, long from, long now,
        Func<string, long, long, CancellationToken, Task<Batch>> fetch, CancellationToken stop)
    {
        var scope = $"{account}:{metric}";
        var cursor = writer.Run(r => r.GetProgress(scope) is { } text
            ? JsonSerializer.Deserialize(text, XiaomiJson.Default.Cursor)! : new Cursor(from, from - 1, 0), confirm: false);
        if (now < from || now < cursor.Through) return false;
        // Advance a contiguous range. Extending "from" into the past fills only the missing prefix.
        var reconcile = now - cursor.Reconciled >= 21600;
        var start = Math.Max(Math.Max(from, cursor.From), cursor.Through + 1 - (reconcile ? 7 * Day : FitnessBlock));
        try
        {
            while (start <= now)
            {
                // Fitness selects by block start: 08:00:01 already excludes the whole 08:00–09:59 block.
                var first = metric == "sport" ? start : start - start % FitnessBlock;
                var end = Math.Min(now, first + Day - 1);
                await Read(first, end, cursor with
                {
                    Through = Math.Max(cursor.Through, end),
                    Reconciled = end == now && reconcile ? now : cursor.Reconciled
                }, keepFrom: reconcile && first < start ? start : 0);
                start = end + 1;
            }
            while (from < cursor.From)
            {
                var earlier = Math.Max(from, cursor.From - Day);
                await Read(earlier, cursor.From - 1, cursor with { From = earlier });
            }
            return true;
        }
        catch (LoginRequired) { throw; }
        catch (Exception e) when (e is JsonException or InvalidDataException or FormatException or OverflowException)
        {
            writer.Run(r =>
            {
                new DriftProbe(r, metric, metric).Broken(e is InvalidDataException ? e.Message : "response");
                return 0;
            }, confirm: false);
            writer.RecordReadFailure(new InvalidDataException("小米返回的记录无法解析。"), metric);
        }
        catch (Exception e) when (!stop.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException)
        {
            var reason = e switch
            {
                ServiceError => e.Message,
                HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
                _ => e.GetType().Name
            };
            writer.RecordReadFailure(new IOException("小米云请求失败：" + reason), metric);
        }
        return false;

        async Task Read(long first, long last, Cursor next, long keepFrom = 0)
        {
            var batch = await fetch(metric, first, last, stop);
            stop.ThrowIfCancellationRequested();
            var observed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // The extra prefix of a seven-day read can fall outside the revision cache.
            var samples = batch.Rows.Select(row => Sample.Parse(row, metric)).Where(s => s.Time >= keepFrom).ToArray();
            writer.Run(r =>
            {
                var probe = new DriftProbe(r, metric, metric, observed);
                foreach (var field in batch.PageFields) probe.Field("page", field);
                foreach (var group in samples.GroupBy(s => s.Time / 3600))
                {
                    // Seven days plus the boundary hour. An old backfill must not displace a newer slot.
                    var slot = $"{scope}:hour:{group.Key % (7 * 24 + 1)}";
                    var stored = r.GetProgress(slot) is { } text ? JsonSerializer.Deserialize(text, XiaomiJson.Default.RevisionHour) : null;
                    var bucket = stored?.Hour == group.Key ? stored : new RevisionHour(group.Key, []);
                    var dirty = false;
                    foreach (var sample in group)
                    {
                        stop.ThrowIfCancellationRequested();
                        probe.Variant("key", sample.Metric, sample.Row);
                        dirty |= sample.Write(r, account, observed, bucket.Seen);
                    }
                    if (dirty && !(stored?.Hour > group.Key))
                        r.SetProgress(slot, JsonSerializer.Serialize(bucket, XiaomiJson.Default.RevisionHour));
                }
                r.SetProgress(scope, JsonSerializer.Serialize(next, XiaomiJson.Default.Cursor));
                return 0;
            }, failureScope: metric);
            cursor = next;
        }
    }
}
