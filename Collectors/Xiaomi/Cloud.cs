using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orisumi.Collectors.Xiaomi;

internal sealed class Cloud(HttpClient client, Session session)
{
    internal const string Fitness = "/app/v1/data/get_fitness_data_by_time";
    internal const string Sports = "/app/v1/data/get_sport_records_by_time";
    internal static HttpClient Client()
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Macintosh; Intel Mac OS X) Orisumi/1.0");
        return http;
    }

    internal async Task<Batch> Fetch(string metric, long start, long end, CancellationToken stop)
    {
        var sport = metric == "sport";
        var query = new JsonObject { ["start_time"] = start, ["end_time"] = end };
        if (sport) query["limit"] = 50;
        else query["key"] = metric;
        var seen = new HashSet<string>();
        var batch = new Batch([]);
        while (true)
        {
            var page = await Request(sport ? Sports : Fitness, query, stop);
            var items = page.Required(sport ? "sport_records" : "data_list");
            if (items.ValueKind != JsonValueKind.Array) throw new InvalidDataException("data_list");
            batch.PageFields.UnionWith(page.EnumerateObject().Select(p => p.Name));
            batch.Rows.AddRange(items.EnumerateArray());
            var more = page.Required("has_more");
            if (more.ValueKind == JsonValueKind.False || more.GetRawText() == "0") return batch;
            if (more.ValueKind != JsonValueKind.True && more.GetRawText() != "1") throw new InvalidDataException("has_more");
            var cursor = page.Required("next_key");
            if (cursor.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
                string.IsNullOrWhiteSpace(cursor.ToString()) || !seen.Add(cursor.ToString()) || seen.Count >= 200)
                throw new InvalidDataException("next_key");
            query["next_key"] = cursor.ToString();
        }
    }

    private async Task<JsonElement> Request(string path, JsonObject query, CancellationToken stop)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(8), (uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60));
        var key = SHA256.HashData([.. Convert.FromBase64String(session.Security), .. nonce]);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://hlth.io.mi.com" + path);
        request.Headers.Add("Cookie", session.Cookies);
        request.Content = new FormUrlEncodedContent(Sign(path, query.ToJsonString(), nonce, key));
        using var response = await client.SendAsync(request, stop);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new LoginRequired();
        response.EnsureSuccessStatusCode();
        byte[] bytes;
        try { bytes = Convert.FromBase64String(await response.Content.ReadAsStringAsync(stop)); }
        catch (FormatException) { throw new IOException("小米云未返回数据包。"); }
        Transform(bytes, key);
        var root = JsonSerializer.Deserialize(bytes, XiaomiJson.Default.JsonElement);
        var code = root.Required("code");
        if (code.GetRawText() != "0")
        {
            if (code.ToString() is "401" or "403" or "-6" or "-10001") throw new LoginRequired();
            throw new ServiceError(code.ValueKind == JsonValueKind.Number ? code.ToString() : "unknown");
        }
        return root.Required("result");
    }

    // The Xiaomi health protocol signs once before encrypting and once over the encoded fields.
    internal static Dictionary<string, string> Sign(string path, string json, byte[] nonce, byte[] key)
    {
        string Hash(string fields) => Convert.ToBase64String(SHA1.HashData(
            Encoding.UTF8.GetBytes($"POST&{path}&data={fields}&{Convert.ToBase64String(key)}")));
        string Encode(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Transform(bytes, key);
            return Convert.ToBase64String(bytes);
        }
        var data = Encode(json);
        var hash = Encode(Hash(json));
        return new()
        {
            ["data"] = data, ["rc4_hash__"] = hash,
            ["signature"] = Hash($"{data}&rc4_hash__={hash}"), ["_nonce"] = Convert.ToBase64String(nonce)
        };
    }

    // RC4-drop[1024], restarted for each field as required by the upstream wire format.
    internal static void Transform(Span<byte> bytes, ReadOnlySpan<byte> key)
    {
        Span<byte> state = stackalloc byte[256];
        for (int i = 0; i < 256; i++) state[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + state[i] + key[i % key.Length]) & 255;
            (state[i], state[j]) = (state[j], state[i]);
        }
        j = 0;
        for (int n = -1024; n < bytes.Length; n++)
        {
            int i = (n + 1) & 255;
            j = (j + state[i]) & 255;
            (state[i], state[j]) = (state[j], state[i]);
            if (n >= 0) bytes[n] ^= state[(state[i] + state[j]) & 255];
        }
    }
}

internal static class Fields
{
    internal static JsonElement Required(this JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var field) ? field : throw new InvalidDataException(name);
}

internal sealed class LoginRequired() : IOException("小米运动健康会话不可用，请重新运行 xiaomi login。");
internal sealed class ServiceError(string code) : IOException($"小米服务返回错误 {code}");
internal sealed record Batch(List<JsonElement> Rows)
{
    internal HashSet<string> PageFields { get; } = [];
}
