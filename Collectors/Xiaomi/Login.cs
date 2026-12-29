using System.Diagnostics;
using System.Text.Json;
using Orisumi.Core;

namespace Orisumi.Collectors.Xiaomi;

internal static class Login
{
    internal static async Task Run(Instance instance, CancellationToken stop)
    {
        using var client = Cloud.Client();
        try
        {
            var session = await Scan(client, stop);
            var today = XiaomiCollector.BeijingDate(DateTimeOffset.UtcNow);
            var day = XiaomiCollector.Midnight(today);
            await new Cloud(client, session).Fetch("heart_rate", day.ToUnixTimeSeconds(), day.AddDays(1).ToUnixTimeSeconds() - 1, stop);
            await Keychain.Save(instance, session, stop);
            var config = instance.Store.XiaomiConfig;
            if (!File.Exists(config))
            {
                using var file = new FileStream(config, FileMode.CreateNew, FileAccess.Write);
                JsonSerializer.Serialize(file, new Settings(today), XiaomiJson.Default.Settings);
            }
            Console.WriteLine("已验证小米运动健康会话并存入本机钥匙串。首次启用请运行 capture start。");
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new IOException("小米登录超时。"); }
        catch (Exception e) when (e is HttpRequestException or FormatException or JsonException or InvalidDataException or InvalidOperationException)
        {
            throw new IOException("小米登录或读取验证失败，请检查网络和扫码账号。");
        }
    }

    private static async Task<Session> Scan(HttpClient client, CancellationToken stop)
    {
        const string url = "https://account.xiaomi.com/longPolling/loginUrl?_qrsize=480&qs=%253Fsid%253Dxiaomiio%2526_json%253Dtrue" +
            "&callback=https%3A%2F%2Fsts.api.io.mi.com%2Fsts&_hasLogo=false&sid=xiaomiio&serviceParam=&_locale=zh_CN&_dc=";
        var qr = await Payload(client, new(HttpMethod.Get, url + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), stop);
        var poll = XiaomiUrl(qr.Required("lp"));
        var image = await client.GetByteArrayAsync(XiaomiUrl(qr.Required("qr")), stop);
        var directory = Directory.CreateTempSubdirectory("orisumi-xiaomi-");
        try
        {
            var path = Path.Combine(directory.FullName, "Orisumi-Xiaomi.png");
            await File.WriteAllBytesAsync(path, image, stop);
            Console.WriteLine("用手机「设置 → 小米账号 → 扫一扫」确认。使用米家登录入口，只保存运动健康会话。");
            using var preview = Process.Start(new ProcessStartInfo("/usr/bin/qlmanage")
                { ArgumentList = { "-p", path } }) ?? throw new IOException("无法显示二维码。");
            try
            {
                var until = DateTimeOffset.UtcNow.AddSeconds(qr.Required("timeout").GetInt32());
                while (!preview.HasExited && DateTimeOffset.UtcNow < until)
                {
                    JsonElement result;
                    try { result = await Payload(client, new(HttpMethod.Get, poll), stop); }
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested) { continue; }
                    if (result.Required("code").GetInt32() == 0 && result.TryGetProperty("passToken", out _))
                        return await Exchange(client, result, stop);
                    await Task.Delay(1000, stop);
                }
                throw new IOException("二维码已关闭或过期。");
            }
            finally { if (!preview.HasExited) preview.Kill(); }
        }
        finally { directory.Delete(true); }
    }

    private static async Task<Session> Exchange(HttpClient client, JsonElement login, CancellationToken stop)
    {
        var id = login.Required("userId").ToString();
        var request = new HttpRequestMessage(HttpMethod.Get, "https://account.xiaomi.com/pass/serviceLogin?_json=true&sid=miothealth");
        request.Headers.Add("Cookie", $"userId={id}; passToken={login.Required("passToken").GetString()}");
        var result = await Payload(client, request, stop);
        if (id.Length == 0 || id != result.Required("userId").ToString()) throw new LoginRequired();
        using var redirect = await client.GetAsync(XiaomiUrl(result.Required("location")), stop);
        redirect.EnsureSuccessStatusCode();
        var cookies = redirect.Headers.GetValues("Set-Cookie").Select(line => line.Split(';')[0])
            .Where(cookie => !cookie.StartsWith("passToken=", StringComparison.OrdinalIgnoreCase));
        return new(Keychain.Hash(id), string.Join("; ", cookies), result.Required("ssecurity").GetString()!);
    }

    internal static Uri XiaomiUrl(JsonElement field)
    {
        if (Uri.TryCreate(field.GetString(), UriKind.Absolute, out var url) && url.Scheme == "https" &&
            url.IsDefaultPort && url.UserInfo.Length == 0 && (url.IdnHost.EndsWith(".xiaomi.com", StringComparison.Ordinal)
            || url.IdnHost.EndsWith(".io.mi.com", StringComparison.Ordinal))) return url;
        throw new InvalidDataException("小米登录地址无效。");
    }

    private static async Task<JsonElement> Payload(HttpClient client, HttpRequestMessage request, CancellationToken stop)
    {
        using (request)
        using (var response = await client.SendAsync(request, stop))
        {
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(stop);
            const string prefix = "&&&START&&&";
            if (text.StartsWith(prefix, StringComparison.Ordinal)) text = text[prefix.Length..];
            return JsonSerializer.Deserialize(text, XiaomiJson.Default.JsonElement);
        }
    }
}
