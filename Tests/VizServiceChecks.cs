#:project ../Viz/Server/Orisumi.Viz.csproj
#:property AssemblyName=VizServiceChecks
#:property PublishAot=false

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;
using Orisumi.Query;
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
Check(Read("overview").Lifetime(now).TotalMinutes == 1, "live overview");
Check(Read("events", "?to=2026-12-23T00:00:00Z").Lifetime(now).TotalMinutes == 1, "active day");
Check(Read("events", "?to=2026-12-21T00:00:00Z").Lifetime(now).TotalMinutes == 10, "historical data");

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

var temp = Directory.CreateTempSubdirectory("orisumi-viz-");
try
{
    var store = new Store(temp.FullName);
    var at = DateTimeOffset.Parse("2026-07-31T12:00:00Z").ToUnixTimeMilliseconds();
    using (var writer = new SegmentStreamWriter(store.Root, CodexSchema.Schema, "fixture", clockUtcMs: () => at))
        writer.Run(r => r.WriteEvent("item", at, new Dictionary<string, object?>
            { ["thread"] = "t", ["kind"] = "@file", ["recorded_at"] = at }));

    var queries = new Queries(store, default);
    async Task<IResult> Get(string name, string query)
    {
        var req = new DefaultHttpContext().Request;
        req.Method = "GET";
        req.QueryString = new QueryString(query);
        return await queries.Handle(name, req);
    }
    async Task Expect(string name, string query, int status) =>
        Check(await Get(name, query) is IStatusCodeHttpResult result && result.StatusCode == status, name + query);

    await Expect("rules", "?key=test", 404);
    await Expect("events", "?store=other", 400);
    await Expect("events", "?match=%00", 400);
    await Expect("show", "?ref=%40file", 400);
    await Expect("raw/rows", "?table=agent.event&table=other.event", 400);
    await Expect("raw/rows", "?table=--help", 400);
    await Expect("raw/rows", "?table=codex.item&limit=1&limit=2", 400);
    await Expect("said", "?context=1", 502);
    await Expect("events", "?from=invalid", 502);
    await Expect("show", "?ref=codex/00000000000000000000000000000000/1", 502);
    var rowsQuery = await Get("raw/rows", "?table=codex.item&where=thread%3Dt&where=kind%3D%40file");
    Check(rowsQuery is FileContentHttpResult result && Encoding.UTF8.GetString(result.FileContents.Span).Contains("@file"),
        "repeated filters and literal values");
    var values = await Get("raw/values", "?table=codex.item&field=kind&field=thread&time-zone=Asia%2FTokyo");
    Check(values is FileContentHttpResult lines &&
        Encoding.UTF8.GetString(lines.FileContents.Span).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 2,
        "selected fields");

    // A worker fails after discovery when a segment is missing its column declarations.
    var path = temp.EnumerateFiles("*.sqlite", SearchOption.AllDirectories).Single().FullName;
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
    {
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "DROP TABLE _fields";
        command.ExecuteNonQuery();
    }
    await Expect("raw/tables", "", 502);

    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    var stopped = new Queries(store, cancelled.Token);
    var stoppedRequest = new DefaultHttpContext().Request;
    stoppedRequest.Method = "GET";
    Check(await stopped.Handle("overview", stoppedRequest) is IStatusCodeHttpResult { StatusCode: 504 }, "service stopped");
}
finally
{
    foreach (var file in temp.EnumerateFiles("*.sqlite", SearchOption.AllDirectories))
        if (file.IsReadOnly) Store.SetReadOnly(file.FullName, false);
    temp.Delete(true);
}

using var text = new StringWriter();
var output = new JsonOutput(bytes => text.WriteLine(Encoding.UTF8.GetString(bytes)));
var range = new QueryRange(TimeZoneInfo.Utc, 0, 100);
void Emit(string kind, string data, string source = "windows") =>
    Timeline.Write(output, new EventEntry(1, 2, "one", null, source, kind, "summary", null, null,
        System.Text.Json.Nodes.JsonNode.Parse(data)!.AsObject()), range);
Emit("attention", """{"app":"浏览器","app_id":"id","remote":{"device":"two"},"title":"title","tab":{"url":"url"}}""");
Emit("presence", """{"state":"active","estimated":true}""");
Emit("mouse_press", """{"button":0,"x":null,"y":72,"held_ms":310}""", "macos");
Emit("key_press", """{"code":3,"scan_code":7,"is_extended":1}""");
Emit("tool", """{"session":"s","parameters":"unused"}""", "codex");
Emit("visit", """{"url":"https://example.test","browser":"edge","title":"x"}""");
var rows = text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
    .Select(line => JsonElement.Parse(line)).ToArray();
var window = rows[0].GetProperty("data");
Check(rows.Length == 6 && window.GetProperty("app").GetString() == "浏览器" &&
    rows[0].GetProperty("source").GetString() == "windows" && window.GetProperty("remote").GetProperty("device").GetString() == "two" &&
    !window.TryGetProperty("title", out _) && !window.TryGetProperty("tab", out _), "window projection");
Check(rows[1].GetProperty("data").GetProperty("estimated").GetBoolean(), "keep presence");
Check(rows[2].GetProperty("data").GetProperty("held_ms").GetInt32() == 310 &&
    rows[2].GetProperty("data").GetProperty("x").ValueKind == JsonValueKind.Null &&
    rows[3].GetProperty("data").GetProperty("is_extended").GetInt32() == 1, "control room inputs");
Check(rows[4].GetProperty("source").GetString() == "codex" &&
    rows[4].GetProperty("data").GetProperty("session").GetString() == "s" &&
    rows[5].GetProperty("data").GetProperty("browser").GetString() == "edge", "projects and visits");
Console.WriteLine("PASS: Viz organizations, origins, read-only queries, assets and timeline");

static ClaimsPrincipal User(string owner, string sub = "user") =>
    new(new ClaimsIdentity([new Claim("owner", owner), new Claim("sub", sub)], "test"));

static ReadRequest Read(string name, string query = "")
{
    var request = new DefaultHttpContext().Request;
    request.QueryString = new QueryString(query);
    return new(name, request.Query, false);
}

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
}
