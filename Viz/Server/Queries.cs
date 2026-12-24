using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Viz;

internal sealed class Queries(Store store, CancellationToken stopping, bool development = false)
{
    internal static readonly string Version = typeof(Queries).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    private static readonly string QueryVersion = typeof(EventQuery).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    private const int MaxBytes = 512 * 1024 * 1024;
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = MaxBytes });
    private readonly SemaphoreSlim workers = new(4);
    private readonly Dictionary<(int Generation, string Key), Task<ArraySegment<byte>>> running = new();
    private int generation;

    public async Task<IResult> Handle(string name, HttpRequest request)
    {
        if (HttpMethods.IsPost(request.Method) && name == "refresh")
        {
            lock (running)
            {
                generation++;
                cache.Clear();
            }
            return Results.Json(new { });
        }
        if (!HttpMethods.IsGet(request.Method) || (name != "about" && !ReadRequest.Supports(name)))
            return Error(404, "没有这个读取命令");
        if (name == "about")
            return Results.Json(new { version = QueryVersion, viz = development ? "dev" : Version, store = development ? store.Root : null });

        try
        {
            var timeline = name == "events" && request.Headers["X-Orisumi-View"] == "timeline";
            var read = new ReadRequest(name, request.Query, timeline);
            var key = (timeline ? "timeline/" : "") + name + request.QueryString.Value;
            var bytes = await Read(key, read).WaitAsync(request.HttpContext.RequestAborted);
            var type = name == "overview" && !request.Query.ContainsKey("from") ? "application/json" : "application/x-ndjson";
            return Results.Bytes(bytes.AsMemory(), type + "; charset=utf-8");
        }
        catch (ArgumentException e) { return Error(400, e.Message); }
        catch (InvalidDataException e) { return Error(502, e.Message); }
        catch (OperationCanceledException) { return Error(504, "读取中止或超时"); }
    }

    private static IResult Error(int code, string error) => Results.Json(new { error }, statusCode: code);

    private Task<ArraySegment<byte>> Read(string key, ReadRequest read)
    {
        lock (running)
        {
            if (cache.TryGetValue<ArraySegment<byte>>(key, out var bytes)) return Task.FromResult(bytes);
            var entry = (generation, key);
            if (running.TryGetValue(entry, out var pending)) return pending;
            if (running.Count >= 40) throw new InvalidDataException("当前读取较多，请稍后再试。");
            return running[entry] = Task.Run(async () =>
            {
                try
                {
                    await workers.WaitAsync(stopping);
                    ArraySegment<byte> output;
                    try
                    {
                        if (entry.generation != Volatile.Read(ref generation)) throw new OperationCanceledException();
                        output = Run(read);
                    }
                    finally { workers.Release(); }
                    lock (running)
                        if (entry.generation == generation)
                            cache.Set(key, output, new MemoryCacheEntryOptions()
                                .SetSize(output.Array!.Length + key.Length * 2 + 256)
                                .SetAbsoluteExpiration(read.Lifetime(DateTimeOffset.UtcNow)));
                    return output;
                }
                finally
                {
                    lock (running) running.Remove(entry);
                }
            });
        }
    }

    private ArraySegment<byte> Run(ReadRequest read)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var bytes = new MemoryStream();
        try
        {
            if (development && !Instance.IsStore(store.Root))
                throw new InvalidDataException($"不是 Orisumi 存储（没有 instance.json 或 v6 数据目录）：{store.Root}");
            var output = new JsonOutput(row =>
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (bytes.Length + row.Length + 1 > MaxBytes)
                    throw new InvalidDataException("结果超过 512 MiB，请缩短查询范围。");
                bytes.Write(row);
                bytes.WriteByte((byte)'\n');
            });
            QueryExecution.Run(timeout.Token, () => read.Write(store, output));
            return new ArraySegment<byte>(bytes.GetBuffer(), 0, (int)bytes.Length);
        }
        catch (Exception e) when (e is ArgumentException or IOException or JsonException or SqliteException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("orisumi: " + e.Message, e);
        }
    }
}
