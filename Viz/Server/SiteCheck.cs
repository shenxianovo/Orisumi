using System.Net;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Viz;

internal static class SiteCheck
{
    internal static async Task Run(Site site)
    {
        SegmentContract.RequireCurrent(Instance.Open(Instance.ProductionRoot()).Store, recoverJournals: false);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{site.Port}/")
        };
        client.DefaultRequestHeaders.Host = site.PublicUrl.Authority;
        await Check(client, site.Issuer, CancellationToken.None);
    }

    internal static async Task Check(HttpClient client, Uri issuer, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            // systemctl restart returns before Kestrel binds the port.
            while (true)
            {
                try
                {
                    if (await client.GetStringAsync("healthz", deadline.Token) != "ok")
                        throw new IOException("Viz 健康检查未通过。");
                    break;
                }
                catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ConnectionError)
                {
                    await Task.Delay(150, deadline.Token);
                }
            }
            using var api = await client.GetAsync("api/inventory", deadline.Token);
            if (api.StatusCode != HttpStatusCode.Unauthorized) throw new IOException("Viz 匿名 API 未返回 401。");
            using var page = await client.GetAsync("/", deadline.Token);
            if (page.StatusCode != HttpStatusCode.Found || page.Headers.Location is not { IsAbsoluteUri: true } login ||
                login.Scheme != Uri.UriSchemeHttps || login.Authority != issuer.Authority)
                throw new IOException("Viz 首页没有跳转到登录服务。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("Viz 启动检查超时。");
        }
        catch (HttpRequestException error) { throw new IOException($"Viz 启动检查失败：{error.Message}", error); }
    }
}
