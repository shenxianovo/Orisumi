#:project ../Host/Viz/Orisumi.Viz.csproj
#:property AssemblyName=VizServiceChecks
#:property PublishAot=false

using System.Security.Claims;
using System.Text;
using System.Text.Json;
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
Check(Assets.HasHash("/assets/App-DcAIio-m.js") && Assets.HasHash("/assets/world-C9sIbd-I.glb")
    && Assets.HasHash("/assets/block-pick-1Wn0f_nA.wav")
    && Assets.HasHash("/assets/archivo-latin-wdth-normal-DY7AcnAa.woff2"), "Vite hashed files");
Check(!Assets.HasHash("/index.html") && !Assets.HasHash("/assets/App.js")
    && !Assets.HasHash("/api/data-12345678.js"), "no immutable cache outside hashed assets");
request.Headers.AcceptEncoding = "gzip, br;q=0";
Check(!Assets.AcceptsBrotli(request), "explicitly disabled Brotli");
request.Headers.AcceptEncoding = "gzip, BR";
Check(Assets.AcceptsBrotli(request), "Brotli with other accepted encodings");
request.Headers.Clear();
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

// A CLI pipe may split a multibyte name, or deliver the end of one row and several more at once.
var events = """
    {"kind":"attention","at":"a","end":"b","source":"windows","device":"one","summary":"x","data":{"app":"浏览器","app_id":"id","remote":{"device":"two"},"title":"title","tab":{"url":"url"}}}
    {"kind":"presence","at":"a","end":"b","device":"one","data":{"state":"active","estimated":true}}
    {"kind":"mouse_press","at":"c","source":"macos","device":"one","data":{"button":0,"x":null,"y":72,"held_ms":310}}
    {"kind":"key_press","at":"d","source":"windows","device":"two","data":{"code":3,"scan_code":7,"is_extended":1}}
    {"kind":"tool","at":"e","source":"codex","data":{"session":"s","parameters":"unused"}}
    {"kind":"visit","at":"f","data":{"url":"https://example.test","browser":"edge","title":"x"}}
    """;
using var output = new MemoryStream();
var input = Encoding.UTF8.GetBytes(events);
using (var timeline = new Timeline(output))
{
    var split = Array.IndexOf(input, (byte)0xe6) + 1;
    timeline.Append(input.AsMemory(0, split));
    timeline.Append(input.AsMemory(split));
    timeline.Finish();
}
var rows = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
    .Select(line => JsonElement.Parse(line)).ToArray();
var window = rows[0].GetProperty("data");
Check(rows.Length == 6 && window.GetProperty("app").GetString() == "浏览器" &&
    rows[0].GetProperty("source").GetString() == "windows" && window.GetProperty("remote").GetProperty("device").GetString() == "two" &&
    !window.TryGetProperty("title", out _) && !window.TryGetProperty("tab", out _), "window projection");
Check(rows[1].GetProperty("data").GetProperty("estimated").GetBoolean(), "keep presence");
Check(rows[2].GetProperty("data").GetProperty("held_ms").GetInt32() == 310 &&
    rows[3].GetProperty("data").GetProperty("is_extended").GetInt32() == 1, "control room inputs");
Check(rows[4].GetProperty("source").GetString() == "codex" &&
    rows[4].GetProperty("data").GetProperty("session").GetString() == "s" &&
    rows[5].GetProperty("data").GetProperty("browser").GetString() == "edge", "projects and visits");
Console.WriteLine("PASS: Viz organizations, origins, read-only CLI options, assets and timeline");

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
