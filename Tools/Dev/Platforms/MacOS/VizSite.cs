using System.Net;
using System.Text.Json;
using Orisumi.Core;
using Orisumi.Desktop;

namespace Orisumi.Dev;

// The live site: a directory that launchd serves behind the login.
internal sealed class VizSite(string root, SystemLocations locations, string config)
{
    private const string Label = "local.orisumi.viz";
    internal string Root => root;
    // Beside the site, because only directories on one volume can be exchanged.
    internal string Staged => root + ".staged";

    internal static VizSite Current()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new(Path.Combine(home, "Library", "Application Support", "Orisumi-Viz"), SystemLocations.Current,
            Path.Combine(home, ".config", "orisumi-viz", "oidc.json"));
    }

    internal void Require()
    {
        if (DirectoryPaths.Resolve(root) != root || !File.Exists(Path.Combine(root, "Orisumi.Viz")))
            throw new IOException($"找不到已安装的站点：{root}");
    }

    // Puts what is in Staged live. If it does not start or answer as it should, the old site is back before this throws.
    internal async Task Replace(Func<CancellationToken, Task> restart, Func<CancellationToken, Task> check, CancellationToken token)
    {
        foreach (var file in new[] { "Orisumi.Viz", "Orisumi.Query.dll", "wwwroot/index.html" })
            if (!File.Exists(Path.Combine(Staged, file))) throw new IOException($"站点构建缺少 {file}。");
        File.SetUnixFileMode(Staged, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // launchd keeps writing here across the exchange and a possible return.
        var log = Path.Combine(root, "viz.log");
        if (File.Exists(log)) File.CreateHardLink(Path.Combine(Staged, "viz.log"), log);
        DirectoryExchange.Exchange(Staged, root);
        try
        {
            await restart(token);
            await check(token);
        }
        catch
        {
            DirectoryExchange.Exchange(Staged, root);
            await restart(CancellationToken.None);
            throw;
        }
        Directory.Delete(Staged, recursive: true);
    }

    internal async Task Check(CancellationToken token)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(config));
        var settings = json.RootElement;
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{settings.GetProperty("port").GetInt32()}/")
        };
        client.DefaultRequestHeaders.Host = new Uri(settings.GetProperty("publicUrl").GetString()!).Authority;
        await Check(client, new Uri(settings.GetProperty("issuer").GetString()!), token);
    }

    internal static async Task Check(HttpClient client, Uri issuer, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            // kickstart returns before Kestrel binds the port.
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
            using var api = await client.GetAsync("api/overview", deadline.Token);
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

    internal async Task Restart(CancellationToken token)
    {
        var service = Launchd.Service(Label);
        var before = await Launchd.Print(locations, service, token);
        var previous = before is not null && Launchd.Pid(before) is int pid ? ProcessIdentity.Of(pid) : null;
        var result = await Launchd.Run(locations, token, "kickstart", "-k", service);
        if (result.Code != 0) throw Launchd.Error("kickstart", service, result.Error);
        // The old process could still answer the same anonymous probes until it releases the port.
        if (previous is not null) await previous.Wait(token);
    }
}
