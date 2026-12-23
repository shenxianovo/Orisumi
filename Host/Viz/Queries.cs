using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace Orisumi.Viz;

internal sealed class Queries(CancellationToken stopping)
{
    internal static readonly string Version = typeof(Queries).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    private static readonly Dictionary<string, string[]> Commands = JsonSerializer.Deserialize<Dictionary<string, string[]>>(
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "commands.json")))!;

    private readonly string cli = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/bin/orisumi");
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 512 * 1024 * 1024 });
    private readonly SemaphoreSlim workers = new(4);
    private readonly Dictionary<(int Generation, string Key), Task<ArraySegment<byte>>> running = new();
    private int generation;

    internal static string[] Arguments(string name, IQueryCollection query)
    {
        if (!Commands.TryGetValue(name, out var allowed)) throw new ArgumentException("没有这个读取命令");
        var args = new List<string>(name.Split('/'));
        foreach (var (key, values) in query)
        {
            if (!allowed.Contains(key)) throw new ArgumentException("不支持的参数 " + key);
            foreach (var item in values)
            {
                var value = item ?? "";
                if (value.Contains('\0')) throw new ArgumentException("参数包含空字符");
                if (key is "ref" or "table")
                {
                    var pattern = key == "ref" ? @"^[a-z0-9_-]+/[0-9a-f]{32}/\d+\z" : @"^[a-z0-9][a-z0-9_-]*\.\w+\z";
                    if (values.Count != 1 || value.StartsWith('-') || !Regex.IsMatch(value, pattern))
                        throw new ArgumentException(key + " 的写法不对");
                    args.Add(value);
                }
                else if (key == "replies") args.Add("--replies");
                // Keep options and values together. A separate @file would be expanded by System.CommandLine.
                else if (value != "") args.Add($"--{key}={value}");
                else args.AddRange(["--" + key, ""]);
            }
        }
        return args.ToArray();
    }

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
        if (!HttpMethods.IsGet(request.Method) || (name != "about" && !Commands.ContainsKey(name)))
            return Error(404, "没有这个读取命令");
        try
        {
            if (name == "about")
            {
                var version = await Read(["--version"]).WaitAsync(request.HttpContext.RequestAborted);
                return Results.Json(new { version = System.Text.Encoding.UTF8.GetString(version.AsSpan()).Trim(), viz = Version, store = (string?)null });
            }
            var args = Arguments(name, request.Query);
            var timeline = name == "events" && request.Headers["X-Orisumi-View"] == "timeline";
            var bytes = await Read(args, timeline).WaitAsync(request.HttpContext.RequestAborted);
            var type = name == "overview" && !request.Query.ContainsKey("from") ? "application/json" : "application/x-ndjson";
            return Results.Bytes(bytes.AsMemory(), type + "; charset=utf-8");
        }
        catch (ArgumentException e) { return Error(400, e.Message); }
        catch (InvalidDataException e) { return Error(502, e.Message); }
        catch (OperationCanceledException) { return Error(504, "读取中止或超时"); }
    }

    private static IResult Error(int code, string error) => Results.Json(new { error }, statusCode: code);

    internal static TimeSpan Lifetime(string[] args, DateTimeOffset now)
    {
        var to = args.FirstOrDefault(a => a.StartsWith("--to=", StringComparison.Ordinal));
        return DateTimeOffset.TryParse(to?[5..], out var end) && end < now ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(1);
    }

    private Task<ArraySegment<byte>> Read(string[] args, bool timeline = false)
    {
        var key = (timeline ? "timeline\0" : "") + string.Join('\0', args);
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
                        output = await Run(args, timeline);
                    }
                    finally { workers.Release(); }
                    lock (running)
                        if (entry.generation == generation)
                            cache.Set(key, output, new MemoryCacheEntryOptions()
                                .SetSize(output.Array!.Length + key.Length * 2 + 256)
                                .SetAbsoluteExpiration(Lifetime(args, DateTimeOffset.UtcNow)));
                    return output;
                }
                finally
                {
                    lock (running) running.Remove(entry);
                }
            });
        }
    }

    private async Task<ArraySegment<byte>> Run(string[] args, bool timeline)
    {
        var info = new ProcessStartInfo(cli) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        try
        {
            var stderr = process.StandardError.ReadToEndAsync(token);
            using var bytes = new MemoryStream();
            using var projection = timeline ? new Timeline(bytes) : null;
            var buffer = new byte[65536];
            long received = 0;
            while (await process.StandardOutput.BaseStream.ReadAsync(buffer, token) is var count && count > 0)
            {
                received += count;
                if (received > 512 * 1024 * 1024)
                    throw new InvalidDataException("结果超过 512 MiB，请缩短查询范围。");
                if (projection == null) bytes.Write(buffer, 0, count);
                else projection.Append(buffer.AsMemory(0, count));
            }
            await process.WaitForExitAsync(token);
            var message = await stderr;
            if (process.ExitCode != 0) throw new InvalidDataException(message.Trim());
            projection?.Finish();
            return new ArraySegment<byte>(bytes.GetBuffer(), 0, checked((int)bytes.Length));
        }
        catch (JsonException error) { throw new InvalidDataException("无法读取时间线事件。", error); }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
