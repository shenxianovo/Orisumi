using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Orisumi.Core;
using Orisumi.Viz;

#if DEBUG
if (args is ["--dev"])
{
    Environment.ExitCode = await Development.Run();
    return;
}
#endif

var site = JsonSerializer.Deserialize<Site>(File.ReadAllBytes(Path.Combine(Site.Config, "oidc.json")), JsonSerializerOptions.Web)!;
if (args is ["--check"])
{
    try { await SiteCheck.Run(site); }
    catch (IOException error)
    {
        Console.Error.WriteLine(error.Message);
        Environment.ExitCode = 1;
    }
    return;
}
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter(typeof(HomeCache).FullName, LogLevel.Information);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new Store(Instance.ProductionRoot()));
builder.Services.AddSingleton(sp =>
{
    var stopping = sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
    return new Queries(sp.GetRequiredService<Store>(), stopping, maps: Queries.Maps(stopping));
});
builder.Services.AddHostedService<HomeCache>();
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, site.Port));
builder.Services.AddDataProtection().SetApplicationName("Orisumi.Viz")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(Site.Config, "keys")));
builder.Services.AddResponseCompression(compression =>
{
    compression.EnableForHttps = true;
    compression.MimeTypes = [.. ResponseCompressionDefaults.MimeTypes, "application/x-ndjson"];
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(cookie =>
    {
        cookie.Cookie.Name = "__Host-orisumi";
        cookie.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        cookie.Cookie.SameSite = SameSiteMode.Lax;
        cookie.ExpireTimeSpan = TimeSpan.FromHours(12);
        cookie.SlidingExpiration = false;
    })
    .AddOpenIdConnect(site.Configure);

var app = builder.Build();
app.Use(async (context, next) =>
{
    var request = context.Request;
    if (!site.AcceptsHost(request.Host))
    {
        context.Response.StatusCode = 400;
        return;
    }
    // The only ingress is the local HTTPS terminator. Do not construct callbacks from forwarded headers.
    request.Host = new HostString(site.PublicUrl.Authority);
    request.Scheme = "https";
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'; base-uri 'none'; object-src 'none'";
    if (request.Path == "/healthz")
    {
        await context.Response.WriteAsync("ok");
        return;
    }
    await next(context);
});
app.UseAuthentication();
app.Use(async (context, next) =>
{
    var request = context.Request;
    if (!Site.Allowed(context.User))
    {
        if (HttpMethods.IsGet(request.Method) && request.Path.Value is "/" or "/raw" or "/raw/")
        {
            var path = request.GetEncodedPathAndQuery();
            await context.ChallengeAsync(OpenIdConnectDefaults.AuthenticationScheme, new AuthenticationProperties
            {
                RedirectUri = RedirectHttpResult.IsLocalUrl(path) ? path : "/"
            });
        }
        else
            await Results.Json(new { error = "请刷新页面重新登录。" }, statusCode: 401).ExecuteAsync(context);
        return;
    }
    if (request.Path.StartsWithSegments("/api") || request.Path == "/auth/logout")
    {
        if (!site.SameOrigin(request))
        {
            context.Response.StatusCode = 403;
            return;
        }
    }
    await next(context);
});
app.UseResponseCompression();
app.UseVizFiles(app.Environment.WebRootFileProvider);
app.MapPost("/auth/logout", async (HttpContext context) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    context.Response.Headers["Clear-Site-Data"] = "\"storage\", \"cache\"";
    return Results.Text("已退出 Orisumi。");
});
var queries = app.Services.GetRequiredService<Queries>();
app.MapMethods("/api/{**name}", ["GET", "POST"], (string name, HttpRequest request) => queries.Handle(name, request));
app.MapFallbackToFile("/", "index.html");
app.MapFallbackToFile("/raw", "index.html");
app.Run();

namespace Orisumi.Viz
{
    internal sealed record Site(Uri PublicUrl, Uri Issuer, string ClientId, string ClientSecret, int Port)
    {
        internal static readonly string Config =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "orisumi-viz");

        public bool AcceptsHost(HostString host) =>
            string.Equals(host.Host, PublicUrl.Host, StringComparison.OrdinalIgnoreCase)
            && (host.Port ?? 443) == PublicUrl.Port;

        public static bool Allowed(ClaimsPrincipal? principal) =>
            principal?.Identity?.IsAuthenticated == true &&
            !string.IsNullOrWhiteSpace(principal.FindFirstValue("sub")) &&
            principal.FindFirstValue("owner") is "built-in" or "quq-zone";

        public bool SameOrigin(HttpRequest request) =>
            (!request.Headers.ContainsKey("Origin") && HttpMethods.IsGet(request.Method)
             || request.Headers.Origin.ToString() == PublicUrl.GetLeftPart(UriPartial.Authority))
            && request.Headers["Sec-Fetch-Site"].ToString() is "" or "same-origin" or "none";

        public void Configure(OpenIdConnectOptions options)
        {
            options.Authority = Issuer.GetLeftPart(UriPartial.Authority);
            options.ClientId = ClientId;
            options.ClientSecret = ClientSecret;
            options.CallbackPath = "/auth/callback";
            options.RemoteSignOutPath = PathString.Empty;
            options.SignedOutCallbackPath = PathString.Empty;
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.ResponseMode = OpenIdConnectResponseMode.Query;
            options.UsePkce = true;
            options.MapInboundClaims = false;
            options.BackchannelHttpHandler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
            // A shared Casdoor application also issues organization-qualified audiences.
            options.TokenValidationParameters.ValidAudiences =
                [ClientId, ClientId + "-org-built-in", ClientId + "-org-quq-zone"];
            options.Events.OnTicketReceived = context =>
            {
                if (!Allowed(context.Principal))
                {
                    context.HandleResponse();
                    context.Response.StatusCode = 403;
                    return Task.CompletedTask;
                }
                var identity = new ClaimsIdentity(context.Principal!.Claims.Where(c => c.Type is "sub" or "owner"),
                    CookieAuthenticationDefaults.AuthenticationScheme);
                context.Principal = new ClaimsPrincipal(identity);
                context.Properties = new AuthenticationProperties { IsPersistent = true };
                return Task.CompletedTask;
            };
            options.Events.OnRemoteFailure = context =>
            {
                context.HandleResponse();
                context.Response.StatusCode = 401;
                return context.Response.WriteAsync("登录失败，请重新打开 Orisumi。");
            };
        }
    }
}
