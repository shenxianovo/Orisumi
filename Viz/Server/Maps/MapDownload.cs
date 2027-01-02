using System.Net;
using System.Net.Http.Headers;
using Orisumi.Core;

namespace Orisumi.Viz;

internal sealed class MapDownload(HttpClient http)
{
    internal sealed record Part(byte[] Data, Uri Url, long Size);

    internal async Task<Part?> Get(Uri url, CancellationToken stop, long? start = null, int length = 0)
    {
        for (int attempt = 1; ; attempt++)
        {
            stop.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("MapCache/1.0");
                if (start.HasValue) request.Headers.Range = new RangeHeaderValue(start, start + length - 1);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                response.EnsureSuccessStatusCode();
                var content = response.Content;
                var range = content.Headers.ContentRange;
                // A server ignoring Range would otherwise buffer the entire planet.
                if (start is long offset && (response.StatusCode != HttpStatusCode.PartialContent ||
                    range?.Length is not long size || range.From != offset || range.To != Math.Min(size, offset + length) - 1))
                    throw new IOException("地图分段响应不完整。");
                var bytes = await content.ReadAsByteArrayAsync(timeout.Token);
                if (start.HasValue && bytes.Length != range!.To - start + 1 ||
                    content.Headers.ContentLength is long count && bytes.Length != count)
                    throw new IOException("地图数据传输中断。");
                return new(bytes, response.RequestMessage?.RequestUri ?? url, range?.Length ?? bytes.Length);
            }
            catch (Exception e) when (attempt < 3 && !stop.IsCancellationRequested &&
                (e is IOException or OperationCanceledException or HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout }
                || e is HttpRequestException { StatusCode: { } code } && (int)code >= 500))
            {
                await Task.Delay(200 * attempt, stop);
            }
        }
    }

    internal static ParallelOptions Parallelism(CancellationToken stop, int limit = 24) =>
        new() { MaxDegreeOfParallelism = limit, CancellationToken = stop };

    // What cannot be read is fetched again the next time.
    internal static T Use<T>(string path, Func<byte[], T> read)
    {
        try { return read(File.ReadAllBytes(path)); }
        catch (Exception e) when (e is not (OperationCanceledException or IOException))
        {
            File.Delete(path);
            throw new IOException("地图缓存损坏：" + Path.GetFileName(path), e);
        }
    }

    internal static void Save(string path, Action<Stream> write)
    {
        var temp = path + ".tmp";
        try
        {
            using (var stream = File.Create(temp)) write(stream);
            AtomicFile.Replace(temp, path);
        }
        finally { File.Delete(temp); }
    }
}
