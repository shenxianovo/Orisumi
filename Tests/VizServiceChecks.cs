#:project ../Host/Viz/Orisumi.Viz.csproj
#:property AssemblyName=VizServiceChecks
#:property PublishAot=false

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Orisumi.Viz;

var site = new Site(new Uri("https://viz.example.test"), new Uri("https://identity.example.test"), "client", "test", 8390);
var options = new OpenIdConnectOptions();
site.Configure(options);
Check(options.UsePkce && !options.MapInboundClaims && options.CallbackPath == "/auth/callback", "authorization code callback");
foreach (var org in new[] { "built-in", "quq-zone" })
{
    Check(Site.Allowed(User(org)), org);
    Check(options.TokenValidationParameters.ValidAudiences.Contains("client-org-" + org), org + " audience");
}
Check(!Site.Allowed(User("other")) && !Site.Allowed(User("quq-zone", "")) && !Site.Allowed(new ClaimsPrincipal()), "closed by default");
Check(site.AcceptsHost(new HostString("VIZ.example.test:443")) && !site.AcceptsHost(new HostString("other.example.test")), "public host");
var now = DateTimeOffset.Parse("2026-12-22T12:00:00Z");
Check(Queries.Lifetime(["overview"], now).TotalMinutes == 1, "live overview");
Check(Queries.Lifetime(["events", "--to=2026-12-23T00:00:00Z"], now).TotalMinutes == 1, "active day");
Check(Queries.Lifetime(["events", "--to=2026-12-21T00:00:00Z"], now).TotalMinutes == 10, "historical data");

var request = new DefaultHttpContext().Request;
request.Method = "GET";
Check(site.SameOrigin(request), "same-origin GET without Origin");
request.Headers["Sec-Fetch-Site"] = "same-site";
Check(!site.SameOrigin(request), "sibling subdomain");
request.Headers.Clear();
request.Method = "POST";
Check(!site.SameOrigin(request), "POST requires Origin");
request.Headers.Origin = "https://viz.example.test";
Check(site.SameOrigin(request), "refresh");
request.Headers.Origin = "https://other.example.test";
Check(!site.SameOrigin(request), "cross-origin");

Check(Args("events", "?kind=a&kind=b&match=%40file").SequenceEqual(["events", "--kind=a", "--kind=b", "--match=@file"]), "repeated options");
Check(Args("raw/rows", "?table=agent.event&where=field").SequenceEqual(["raw", "rows", "agent.event", "--where=field"]), "raw query");
Check(Args("raw/values", "?table=agent.event&field=at&time-zone=Asia%2FTokyo").SequenceEqual(["raw", "values", "agent.event", "--field=at", "--time-zone=Asia/Tokyo"]), "one field of a raw table");
Reject("rules", "?key=test");
Reject("events", "?store=other");
Reject("show", "?ref=%40file");
Reject("raw/rows", "?table=agent.event&table=other.event");
Reject("raw/rows", "?table=--help");
Console.WriteLine("PASS: Viz organizations, origins and read-only CLI options");

static ClaimsPrincipal User(string owner, string sub = "user") =>
    new(new ClaimsIdentity([new Claim("owner", owner), new Claim("sub", sub)], "test"));

static string[] Args(string command, string query)
{
    var request = new DefaultHttpContext().Request;
    request.QueryString = new QueryString(query);
    return Queries.Arguments(command, request.Query);
}

static void Reject(string command, string query)
{
    try { Args(command, query); }
    catch (ArgumentException) { return; }
    throw new Exception("Unexpectedly accepted " + command + query);
}

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
}
