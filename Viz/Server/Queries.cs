using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Viz;

internal sealed class Queries(Store store, CancellationToken stopping, bool development = false, string? names = null, Maps? maps = null)
{
    internal static readonly string Version = typeof(Queries).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    private const int MaxNamesBytes = 1024 * 1024;
    private const int MaxBytes = 512 * 1024 * 1024;
    private MemoryCache cache = NewCache();
    internal static MemoryCache NewCache() => new(new MemoryCacheOptions { SizeLimit = MaxBytes });
    // Everything in here can be fetched again.
    internal static Maps Maps(CancellationToken stopping) => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "orisumi-viz", "maps"), new HttpClient(), stopping);
    private readonly SemaphoreSlim workers = new(4);
    private readonly Places places = new(store, names);
    private (long At, Spot[] Spots) spots;
    private readonly Dictionary<(MemoryCache Cache, string Key), Task<ArraySegment<byte>>> running = new();
    private int generation;
    internal int Generation => Volatile.Read(ref generation);

    // Publish an entire home page at once. Existing readers may finish, but cannot fill the new cache.
    internal bool Publish(MemoryCache next, int expected)
    {
        lock (running)
        {
            if (generation != expected) return false;
            cache.Dispose();
            cache = next;
            return true;
        }
    }

    public async Task<IResult> Handle(string name, HttpRequest request)
    {
        if (HttpMethods.IsPost(request.Method) && name == "refresh")
        {
            Forget();
            return Results.Json(new { });
        }
        if (maps != null && HttpMethods.IsGet(request.Method) && name.StartsWith("map/", StringComparison.Ordinal))
        {
            if (maps.Open(name[4..]) is not { } sheet) return Error(404, "没有这张地图");
            // Asked for by its version, so it never changes. One made meanwhile is not kept under the old one.
            request.HttpContext.Response.Headers.CacheControl = request.Query["v"] == sheet.Version.ToString() ? "private, max-age=31536000, immutable" : "no-store";
            return Results.File(sheet.Path, name.EndsWith(".json", StringComparison.Ordinal) ? "application/json" : "application/octet-stream");
        }
        if (maps != null && HttpMethods.IsGet(request.Method) && name == "map")
        {
            try { return Results.Json(maps.Read(await Task.Run(Spots))); }
            catch (Exception e) when (e is InvalidDataException or IOException or SqliteException) { return Error(502, e.Message); }
        }
        if (places.Writable && HttpMethods.IsPost(request.Method) && name == "places")
        {
            Places.Name? given;
            try { given = await request.ReadFromJsonAsync<Places.Name>(request.HttpContext.RequestAborted); }
            catch (Exception e) when (e is JsonException or BadHttpRequestException or InvalidOperationException) { given = null; }
            if (given is not { Text: not null } || given.Text.Length > 40) return Error(400, "名字最多 40 个字。");
            places.Rename(given with { Text = given.Text.Trim() });
            Forget();
            return Results.Json(new { });
        }
        var activity = name == "activity";
        if (!(activity ? HttpMethods.IsPost(request.Method) : HttpMethods.IsGet(request.Method)) ||
            (name != "about" && !ReadRequest.Supports(name)))
            return Error(404, "没有这个读取命令");
        if (name == "about")
            return Results.Json(new { version = development ? "dev" : Version, store = development ? store.Root : null });

        try
        {
            var read = new ReadRequest(name, request.Query);
            if (activity)
            {
                if (!request.HasJsonContentType()) return Error(400, "需要 JSON 应用名称表。");
                if (request.ContentLength > MaxNamesBytes) return Error(413, "应用名称表超过 1 MiB。");
                if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                    limit.MaxRequestBodySize = MaxNamesBytes;
                var names = await request.ReadFromJsonAsync<Dictionary<string, string>>(request.HttpContext.RequestAborted);
                if (names == null || names.Any(p => p.Value == null || p.Key.Contains('\0') || p.Value.Contains('\0')))
                    return Error(400, "应用名称表格式错误。");
                read.Names = names;
            }
            var bytes = await Read(read).WaitAsync(request.HttpContext.RequestAborted);
            var type = read.Raw ? "application/x-ndjson" : "application/json";
            return Results.Bytes(bytes.AsMemory(), type + "; charset=utf-8");
        }
        catch (BadHttpRequestException e) { return Error(e.StatusCode, "无法读取应用名称表。"); }
        catch (JsonException) { return Error(400, "应用名称表格式错误。"); }
        catch (ArgumentException e) { return Error(400, e.Message); }
        catch (InvalidDataException e) { return Error(502, e.Message); }
        catch (OperationCanceledException) { return Error(504, "读取中止或超时"); }
    }

    private void Forget()
    {
        lock (running)
        {
            generation++;
            cache.Dispose();
            cache = NewCache();
        }
        lock (places) spots = default;
    }

    // The page asks every few seconds while a map is being made.
    private Spot[] Spots()
    {
        var now = Environment.TickCount64;
        lock (places)
        {
            if (spots.Spots == null || now - spots.At > 60_000)
                spots = (now, [.. places.Read().Places.Where(p => p.Ms > 0).Select(p => new Spot(p.Lat, p.Lon, p.Ms))]);
            return spots.Spots;
        }
    }

    private static IResult Error(int code, string error) => Results.Json(new { error }, statusCode: code);

    internal Task<ArraySegment<byte>> Read(ReadRequest read, MemoryCache? preparing = null)
    {
        var key = read.Key;
        lock (running)
        {
            var target = preparing ?? cache;
            if (target.TryGetValue<ArraySegment<byte>>(key, out var bytes)) return Task.FromResult(bytes);
            var entry = (target, key);
            var started = generation;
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
                        if (started != Generation) throw new OperationCanceledException();
                        output = Run(read);
                    }
                    finally { workers.Release(); }
                    var options = new MemoryCacheEntryOptions().SetSize(output.Array!.Length + key.Length * 2 + 256);
                    if (preparing == null) options.SetAbsoluteExpiration(read.Lifetime(DateTimeOffset.UtcNow));
                    lock (running)
                        if (target == cache || preparing != null)
                            target.Set(key, output, options);
                    return output;
                }
                finally
                {
                    lock (running) running.Remove(entry);
                }
            });
        }
    }

    // Enforce the response budget before growing the buffer, including JSON written in chunks.
    private sealed class ResultBuffer(CancellationToken token) : MemoryStream
    {
        private void Check(int count)
        {
            token.ThrowIfCancellationRequested();
            if (Length + count > MaxBytes) throw new InvalidDataException("结果超过 512 MiB，请缩短查询范围。");
        }

        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
    }

    private ArraySegment<byte> Run(ReadRequest read)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var bytes = new ResultBuffer(timeout.Token);
        try
        {
            if (development && !Instance.IsStore(store.Root))
                throw new InvalidDataException($"不是 Orisumi 存储（没有 instance.json 或数据目录）：{store.Root}");
            QueryExecution.Run(timeout.Token, () =>
            {
                if (!read.Raw) JsonSerializer.Serialize(bytes, read.Project(store, places), JsonSerializerOptions.Web);
                else read.WriteRaw(store, new JsonOutput(row =>
                {
                    bytes.Write(row);
                    bytes.WriteByte((byte)'\n');
                }));
            });
            return new ArraySegment<byte>(bytes.GetBuffer(), 0, (int)bytes.Length);
        }
        catch (Exception e) when (e is IOException or JsonException or SqliteException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("orisumi: " + e.Message, e);
        }
    }
}
