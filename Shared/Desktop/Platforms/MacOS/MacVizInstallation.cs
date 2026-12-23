using System.Net;
using System.Text.Json;
using Orisumi.Core;

namespace Orisumi.Desktop;

internal sealed class MacVizInstallation(string site, SystemLocations locations, string config) : IVizInstallation
{
    private const string Label = "local.orisumi.viz";
    public string Site => site;

    internal static MacVizInstallation? Find(Instance instance, SystemLocations locations)
    {
        if (instance.Name != "prod" || instance.Store.Root != Instance.ProductionRoot() ||
            !File.Exists(Path.Combine(locations.Agents, Label + ".plist"))) return null;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new(Path.Combine(home, "Library", "Application Support", "Orisumi-Viz"), locations,
            Path.Combine(home, ".config", "orisumi-viz", "oidc.json"));
    }

    public void Prepare(string staged)
    {
        if (DirectoryPaths.Resolve(Site) != Site || !File.Exists(Path.Combine(Site, "Orisumi.Viz")))
            throw new IOException($"找不到已安装的 Viz：{Site}");
        foreach (var file in new[] { "Orisumi.Viz", "commands.json", "wwwroot/index.html" })
            if (!File.Exists(Path.Combine(staged, file))) throw new IOException($"Viz 安装包缺少 {file}。");
        File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // launchd keeps writing here across the directory exchange and a possible rollback.
        var log = Path.Combine(Site, "viz.log");
        if (File.Exists(log)) File.CreateHardLink(Path.Combine(staged, "viz.log"), log);
    }

    public async Task Apply(CancellationToken token)
    {
        await Restart(token);
        using var json = JsonDocument.Parse(File.ReadAllBytes(config));
        var root = json.RootElement;
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{root.GetProperty("port").GetInt32()}/")
        };
        client.DefaultRequestHeaders.Host = new Uri(root.GetProperty("publicUrl").GetString()!).Authority;
        var issuer = new Uri(root.GetProperty("issuer").GetString()!);
        await Check(client, issuer, token);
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

    public Task Restore(CancellationToken token) => Restart(token);

    private async Task Restart(CancellationToken token)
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
