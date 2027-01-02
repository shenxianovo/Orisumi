#if DEBUG
using System.Net;
using Orisumi.Core;

namespace Orisumi.Viz;

internal static class Development
{
    internal static async Task<int> Run()
    {
        // dotnet run starts in Viz/Server. Resolve relative store paths against the Vite directory.
        var directory = Path.GetFullPath("..");
        var root = Environment.GetEnvironmentVariable("ORISUMI_STORE") is { Length: > 0 } path
            ? Path.GetFullPath(path, directory) : Instance.ProductionRoot();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var queries = new Queries(new Store(root), app.Lifetime.ApplicationStopping, development: true,
            names: Path.Combine(Site.Config, "places.json"), maps: Queries.Maps(app.Lifetime.ApplicationStopping));
        app.MapMethods("/api/{**name}", ["GET", "POST"], (string name, HttpRequest request) =>
        {
            request.HttpContext.Response.Headers.CacheControl = "no-store";
            return Local(request) ? queries.Handle(name, request)
                : Task.FromResult(Results.Json(new { error = "只接受本机页面的请求" }, statusCode: 403));
        });
        await app.StartAsync();
        try
        {
            return await RunProcess.Run("node", ["node_modules/vite/bin/vite.js", "--port", "3021", "--strictPort"],
                null, app.Lifetime.ApplicationStopping, directory: directory,
                environment: new Dictionary<string, string> { ["ORISUMI_VIZ_API"] = app.Urls.Single() });
        }
        finally { await app.StopAsync(); }
    }

    // Vite passes through the original Host, Origin and Fetch Metadata.
    internal static bool Local(HttpRequest request) =>
        request.Host.Value is "127.0.0.1:3021" or "localhost:3021" &&
        (!request.Headers.ContainsKey("Origin") || request.Headers.Origin.ToString() == $"http://{request.Host}") &&
        request.Headers["Sec-Fetch-Site"].ToString() is "" or "same-origin" or "none";
}
#endif
