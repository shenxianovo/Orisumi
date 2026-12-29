using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;
using Orisumi.Query;
using Orisumi.Viz;

internal static class VizServiceChecks
{
    internal static async Task Run()
    {
        var site = new Site(new Uri("https://viz.example.test"), new Uri("https://identity.example.test"), "client", "test", 8390);
        await CheckDeployment();

        static async Task CheckDeployment()
        {
            static async Task Reject(Func<Task> verify, string reason)
            {
                try { await verify(); }
                catch (IOException e) when (e.Message.Contains(reason)) { return; }
                throw new Exception("Expected " + reason);
            }

            var probe = new Probe();
            using var client = new HttpClient(probe) { BaseAddress = new Uri("http://127.0.0.1/") };
            Task Verify() => SiteCheck.Check(client, new Uri("https://login.example.org"), default);
            await Verify();
            probe.Login = new Uri("https://other.example.org/");
            await Reject(Verify, "跳转");
            probe.Api = HttpStatusCode.OK;
            await Reject(Verify, "401");
            probe.Health = "bad";
            await Reject(Verify, "健康");
        }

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
        Check(Read("inventory").Lifetime(now).TotalMinutes == 1, "live inventory");
        Check(Read("nights", "?from=2026-12-22&to=2026-12-22&time-zone=UTC").Lifetime(now).TotalMinutes == 1, "active day");
        foreach (var route in new[] { "nights", "tracks", "pulse" })
        {
            Check(Read(route, "?from=2026-12-21&to=2026-12-21&time-zone=UTC").Lifetime(now).TotalMinutes == 1, route + " includes today");
            Check(Read(route, "?from=2026-12-20&to=2026-12-20&time-zone=UTC").Lifetime(now).TotalMinutes == 10, route + " complete");
        }
        Check(Read("messages", "?from=2026-12-21&to=2026-12-21&time-zone=UTC").Lifetime(now).TotalMinutes == 10, "historical data");
        var raw = Read("raw/rows", "?table=codex.item&to=2026-12-21&time-zone=Pacific%2FHonolulu");
        Check(raw.Lifetime(DateTimeOffset.Parse("2026-12-22T09:00Z")).TotalMinutes == 1 &&
            raw.Lifetime(DateTimeOffset.Parse("2026-12-22T11:00Z")).TotalMinutes == 10, "raw upper day in page time zone");
        var spring = new ViewRange("2026-03-07", "2026-03-07", QueryRange.ResolveZone("America/New_York"), now.ToUnixTimeMilliseconds());
        Check(spring.Range.To - spring.Range.From == 23 * 3_600_000 && spring.DayAt(spring.Range.To - 1) == spring.First &&
            spring.DayAt(spring.Range.To) == spring.First.AddDays(1), "06:00 day boundary across DST");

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
                writer.Run(r =>
                {
                    long Message(string type, long time, string text) => r.WriteEvent("item", at, new Dictionary<string, object?>
                    {
                        ["thread"] = "@file", ["kind"] = "item_completed", ["item_id"] = type, ["item_type"] = type,
                        ["recorded_at"] = time, ["completed_at"] = time,
                        ["content"] = JsonSerializer.Serialize(new { parts = new[] { new { type = "text", text } } })
                    });
                    Message("UserMessage", at - 1, "question");
                    return Message("AgentMessage", at, "answer");
                });

            var codexPath = temp.EnumerateFiles("*.sqlite", SearchOption.AllDirectories).Single().FullName;
            var six = DateTimeOffset.Parse("2026-08-01T06:00:00+08:00").ToUnixTimeMilliseconds();
            var before = six - 600_000;
            var after = six + 600_000;
            using (var writer = new SegmentStreamWriter(store.Root, BilibiliSchema.Schema, "fixture", clockUtcMs: () => after))
                writer.Run(r =>
                {
                    long Watch(long viewed, long progress, string account = "1") => r.WriteState("history_item", $"{account}/archive:7", "set", viewed, null,
                        new Dictionary<string, object?> { ["account"] = account, ["business"] = "archive", ["media_key"] = "av:7",
                            ["viewed_at"] = viewed, ["progress_ms"] = progress });
                    Watch(at, 1000);
                    Watch(before, 2000);
                    Watch(after, 3000);
                    Watch(after, 1000, "2");
                    r.WriteState("folder_item", "1/2/av:7", "set", after, null, new Dictionary<string, object?> { ["present"] = 0 });
                    return r.WriteState("folder_item", "1/2/av:7", "set", after + 86_400_000, null,
                        new Dictionary<string, object?> { ["present"] = 1 });
                });
            using (var writer = new SegmentStreamWriter(store.Root, XSchema.Schema, "fixture", clockUtcMs: () => at))
                writer.Run(r =>
                {
                    long Likes(long time, string ids) => r.WriteEvent("list_read", time, new Dictionary<string, object?>
                    {
                        ["account"] = "1", ["list"] = "likes", ["requested_at"] = time, ["first_page"] = 1, ["post_ids"] = ids
                    });
                    Likes(at - 1000, """["2"]""");
                    return Likes(at, """["4","3","2"]""");
                });
            using (var writer = new SegmentStreamWriter(store.Root, BrowserSchema.Schema, "fixture", clockUtcMs: () => at))
                foreach (var browser in new[] { "chrome", "" })
                    writer.Run(r => r.WriteEvent("visit", at, new Dictionary<string, object?>
                    {
                        ["browser"] = browser, ["profile_id"] = "p", ["visit_id"] = "v", ["url"] = "https://www.example.org/path",
                        ["visited_at"] = at, ["is_local"] = 1, ["transition"] = "link"
                    }));
            using (var writer = new SegmentStreamWriter(store.Root, XiaomiSchema.Schema, "fixture", clockUtcMs: () => at))
            {
                void Sample(string metric, long time, string content, string sid = "band") => writer.Run(r => r.WriteEvent("sample", at,
                    new Dictionary<string, object?> { ["account"] = "a", ["metric"] = metric, ["sid"] = sid, ["sampled_at"] = time, ["content"] = content }));
                Sample("heart_rate", at, """{"bpm":60}""");
                Sample("heart_rate", at + 1000, """{"bpm":81}""");
                // The phone counts the same walk a minute later, and alone another one while the band is off.
                Sample("steps", at, """{"steps":17}""");
                Sample("steps", at + 60_000, """{"steps":12}""", "phone");
                Sample("steps", at + 600_000, """{"steps":9}""", "phone");
                Sample("stress", at, """{"stress":20}""");
                Sample("spo2", at, """{"spo2":97}""");
                Sample("stress", at + 600_000, """{"stress":0}""");
                var second = at / 1000;
                Sample("sleep", at, $$"""{"bedtime":{{second-3600}},"wake_up_time":{{second}},"avg_spo2":98,"min_spo2":95,"avg_hrv":52,"avg_breath":16}""");
                Sample("sleep", at + 14_400_000, $$"""{"bedtime":{{second+10800}},"wake_up_time":{{second+14400}},"avg_hrv":0}""");
            }
            var clock = at;
            using (var writer = new SegmentStreamWriter(store.Root, DesktopSchema.For(HostIdentity.Read().Platform), "fixture", clockUtcMs: () => clock))
            {
                writer.Run(r =>
                {
                    r.WriteState("process", "p", "set", at, null, new Dictionary<string, object?> { ["app_name"] = "Edit", ["app_id"] = "editor" });
                    r.WriteState("focus", "", "set", at, null, new Dictionary<string, object?> { ["process"] = "p" });
                    r.WriteState("system", "", "set", at, null, new Dictionary<string, object?> { ["afk_state"] = "active" });
                    return r.WriteEvent("mouse_press", at, new Dictionary<string, object?> { ["button"] = 0, ["y"] = 72.5 });
                });
                clock += 60_000;
            }
            CheckRemote(new Store(Path.Combine(temp.FullName, "remote")), at);
            var queries = new Queries(store, default);
            foreach (var dev in new[] { true, false })
            {
                var req = new DefaultHttpContext().Request;
                req.Method = "GET";
                var response = (IValueHttpResult)await new Queries(store, default, dev).Handle("about", req);
                var about = JsonSerializer.SerializeToElement(response.Value);
                Check(about.EnumerateObject().Count() == 2 && about.GetProperty("version").GetString() == (dev ? "dev" : Queries.Version) &&
                    about.GetProperty("store").GetString() == (dev ? store.Root : null), "one Viz build, store path only in development");
            }
            async Task<IResult> Get(string name, string query, string? body = null)
            {
                var req = new DefaultHttpContext().Request;
                req.Method = body == null ? "GET" : "POST";
                if (body != null)
                {
                    req.ContentType = "application/json";
                    req.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
                    req.ContentLength = req.Body.Length;
                }
                req.QueryString = new QueryString(query);
                return await queries.Handle(name, req);
            }
            async Task Expect(string name, string query, int status) =>
                Check(await Get(name, query) is IStatusCodeHttpResult result && result.StatusCode == status, name + query);

            await Expect("rules", "?key=test", 404);
            foreach (var retired in new[] { "events", "said", "overview" }) await Expect(retired, "", 404);
            await Expect("inventory", "?store=other", 400);
            await Expect("inventory", "?time-zone=Invalid%2FZone", 400);
            await Expect("conversation", "?ref=codex/00000000000000000000000000000000/1&time-zone=Invalid%2FZone", 400);
            await Expect("raw/rows", "?table=codex.item&limit=abc", 400);
            await Expect("raw/values", "?table=codex.item&from=invalid", 400);
            await Expect("messages", "?from=%00", 400);
            await Expect("show", "?ref=%40file", 400);
            await Expect("raw/rows", "?table=agent.event&table=other.event", 400);
            await Expect("raw/rows", "?table=--help", 400);
            await Expect("raw/rows", "?table=codex.item&limit=1&limit=2", 400);
            await Expect("pulse", "?from=2026-07-31&to=2026-08-01", 400);
            await Expect("tracks", "?from=invalid", 400);
            await Expect("pulse", "?from=2011-12-30&to=2011-12-30&time-zone=Pacific%2FApia", 400);
            await Expect("activity", "", 404);
            const string day = "?from=2026-07-31&to=2026-07-31&time-zone=UTC";
            async Task<JsonElement> Page(string name, string args = day, string? body = null)
            {
                var response = await Get(name, args, body);
                if (response is not FileContentHttpResult file || !file.ContentType!.StartsWith("application/json"))
                    throw new Exception($"{name}: {JsonSerializer.Serialize(((IValueHttpResult)response).Value)}");
                return JsonElement.Parse(file.FileContents.Span);
            }
            var messages = await Page("messages");
            Check(messages.GetArrayLength() == 1 && messages[0].GetProperty("text").GetString() == "question", "only prompts on the track");
            var talk = await Page("conversation", "?ref=" + Uri.EscapeDataString(messages[0].GetProperty("id").GetString()!));
            Check(talk.GetArrayLength() == 2 && JsonElement.DeepEquals(talk[0], messages[0]) && !talk[1].GetProperty("mine").GetBoolean()
                && talk[1].GetProperty("text").GetString() == "answer", "the same prompt opens a conversation with replies");
            var sites = await Page("sites");
            var visits = await Page("visits", day + "&browser=Google%20Chrome&host=example.org");
            Check(sites.GetProperty("2026-07-31").GetProperty("chrome").GetProperty("example.org").GetInt32() == 1 &&
                visits.GetArrayLength() == 1 && visits[0].GetProperty("url").GetString() == "https://www.example.org/path", "site drill-down");
            var pulse = await Page("pulse");
            var heart = pulse.GetProperty("heart");
            Check(heart.GetArrayLength() == 396 && heart[180].GetDouble() == 70.5 && heart[179].ValueKind == JsonValueKind.Null &&
                pulse.GetProperty("steps")[360].GetInt64() == 17, "pulse uses the grid from 06:00 plus 108 preceding bins");
            Check(pulse.GetProperty("steps").EnumerateArray().Sum(n => n.GetInt64()) == 26, "band and phone count one walk once");
            Check(pulse.GetProperty("stress").EnumerateArray().Select((v, i) => (v, i)).Single(s => s.v.ValueKind != JsonValueKind.Null) is var tense &&
                tense.i == 180 && tense.v.GetDouble() == 20, "stress shares the grid of the pulse, zero is no measurement");
            Check(pulse.GetProperty("spo2")[180].GetDouble() == 97 && pulse.GetProperty("spo2")[179].ValueKind == JsonValueKind.Null,
                "blood oxygen of the whole day, on the same grid");
            var vitals = pulse.GetProperty("vitals");
            Check(vitals.GetArrayLength() == 1 && vitals[0].GetProperty("end").GetInt64() == at &&
                new[] { "spo2", "lowest", "hrv", "breaths" }.Select(name => vitals[0].GetProperty(name).GetInt64()).SequenceEqual([98L, 95L, 52L, 16L]),
                "a short sleep has no vitals");
            var nights = await Page("nights");
            Check(nights.GetArrayLength() == 2 && nights[0].GetProperty("asleepMs").GetInt64() == 3_600_000, "strict three hour gap and short report");
            var summary = await Page("activity", day, "{}");
            Check(JsonElement.DeepEquals(summary, await Page("activity", day, """{"editor":""}""")), "empty alias keeps name");
            Check(await Get("activity", day, new string(' ', 1024 * 1024) + "{}") is IStatusCodeHttpResult { StatusCode: 413 },
                "oversized aliases");
            var renamed = await Page("activity", day, """{"editor":"写作"}""");
            Check(!summary.TryGetProperty("activity", out _) && summary.GetProperty("days")[0].GetProperty("apps").GetProperty("Edit").GetInt64() == 60_000
                && renamed.GetProperty("days")[0].GetProperty("apps").GetProperty("写作").GetInt64() == 60_000, "summary and cache key include app aliases");
            var detail = await Page("activity", day + "&detail=1", "{}");
            Check(JsonElement.DeepEquals(detail.GetProperty("activity"), await Page("windows")), "live and historical window projection");
            var measures = await Page("measures");
            Check(measures.GetProperty("controls")[0].GetProperty("button").GetInt32() == 0 &&
                measures.GetProperty("presses")[0][4].GetDouble() == 72.5, "mouse playback");
            Check((await Page("inventory", "?time-zone=UTC")).GetProperty("first").GetString() == "2026", "first year");
            var tracks = await Page("tracks");
            Check(tracks.GetProperty("rooms").GetArrayLength() == 0, "no unrelated tracks");
            var likes = tracks.GetProperty("liked");
            Check(likes.GetArrayLength() == 2 && likes.EnumerateArray().All(p => p.GetProperty("at").GetInt64() == at) &&
                likes[0].GetProperty("id").GetString() != likes[1].GetProperty("id").GetString() &&
                likes[0].GetProperty("ref").GetString() is { Length: > 0 } reference && reference == likes[1].GetProperty("ref").GetString(),
                "two likes inferred from one list page have distinct IDs and the same evidence");
            using (var writer = new SegmentStreamWriter(store.Root, VRChatSchema.Schema, "fixture", clockUtcMs: () => at))
                writer.Run(r =>
                {
                    r.WriteState("launch", "instant", "set", at, "replay", new Dictionary<string, object?> { ["started_at"] = at });
                    long Line(int line, string kind) => r.WriteEvent("event", at, new Dictionary<string, object?>
                    {
                        ["launch"] = "instant", ["line"] = line, ["kind"] = kind, ["logged_at"] = at,
                        ["location"] = "wrld_one:1", ["player_name"] = "Guest"
                    });
                    Line(1, "joining");
                    Line(2, "player_joined");
                    return Line(3, "left_room");
                });
            var room = (await Page("tracks", "?from=2026-07-31&to=2026-07-31&time-zone=Asia%2FShanghai")).GetProperty("rooms")[0];
            Check(room.GetProperty("players").GetInt32() == 1 && room.GetProperty("guests").GetArrayLength() == 1 &&
                room.GetProperty("guests")[0].GetProperty("name").GetString() == "Guest", "room keeps same-second guests");
            async Task<long[]> Watches(string from, string to) =>
                (await Page("tracks", $"?from={from}&to={to}&time-zone=Asia%2FShanghai")).GetProperty("bilibili")
                    .EnumerateArray().Select(e => e.GetProperty("at").GetInt64()).ToArray();
            Check((await Watches("2026-07-31", "2026-07-31")).SequenceEqual([before]), "05:50 replaces the previous evening's progress");
            Check((await Watches("2026-08-01", "2026-08-01")).SequenceEqual([after, after]), "same media and time on two accounts at 06:10");
            Check((await Watches("2026-07-31", "2026-08-01")).SequenceEqual([before, after, after]), "one last watch per history key and 06:00 day");
            var favorite = (await Page("tracks", "?from=2026-08-02&to=2026-08-02&time-zone=Asia%2FShanghai"))
                .GetProperty("bilibili").EnumerateArray().Single();
            Check(favorite.GetProperty("after").GetInt64() == after, "inferred favorite keeps the previous removal time");
            await Expect("show", "?ref=codex/00000000000000000000000000000000/1", 502);
            var state = await Get("raw/state", "?table=bilibili.history_item&from=2026-08-02&to=2026-08-02&limit=1");
            Check(state is FileContentHttpResult samples &&
                Encoding.UTF8.GetString(samples.FileContents.Span).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray() is { Length: > 1 } points &&
                points.All(p => p.GetProperty("key").GetString() == "1/archive:7") &&
                points[0].GetProperty("total").GetInt32() == 2 && points[0].GetProperty("truncated").GetBoolean(),
                "the raw moment endpoint returns all fields of one object with truncation metadata");
            var rowsQuery = await Get("raw/rows", "?table=codex.item&where=thread%3D%40file&where=kind%3Ditem_completed");
            Check(rowsQuery is FileContentHttpResult result && Encoding.UTF8.GetString(result.FileContents.Span).Contains("@file"),
                "repeated filters and literal values");
            var values = await Get("raw/values", "?table=codex.item&field=kind&field=thread&time-zone=Asia%2FTokyo");
            Check(values is FileContentHttpResult lines &&
                Encoding.UTF8.GetString(lines.FileContents.Span).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 2,
                "selected fields");

            var time = new HomeClock(DateTimeOffset.Parse("2026-08-01T05:59:00Z"));
            using (var noSignal = new CancellationTokenSource())
            {
                queries = new Queries(store, noSignal.Token);
                using var plain = new HomeCache(store, queries, time, NullLogger<HomeCache>.Instance);
                await plain.Update(default);
                noSignal.Cancel();
                await Expect("measures", day, 504);
            }
            using var readers = new CancellationTokenSource();
            queries = new Queries(store, readers.Token);
            using var home = new HomeCache(store, queries, time, NullLogger<HomeCache>.Instance);
            File.Create(store.ReplicaUpdated).Dispose();
            await home.Update(default);
            async Task<ReadOnlyMemory<byte>> CachedDay() =>
                ((FileContentHttpResult)await Get("activity", day + "&detail=1", "{}")).FileContents;
            var original = await CachedDay();
            await home.Update(default);
            Check(original.Equals(await CachedDay()), "no rebuild between replica updates");
            File.SetLastWriteTimeUtc(store.ReplicaUpdated, File.GetLastWriteTimeUtc(store.ReplicaUpdated).AddSeconds(1));
            await home.Update(default);
            Check(!original.Equals(await CachedDay()), "completed sync replaces the previous results");
            var beforeRefresh = await CachedDay();
            await Get("refresh", "", "{}");
            Check(!beforeRefresh.Equals(await CachedDay()), "manual refresh discards prepared results immediately");
            await home.Update(default);
            time.Now = time.Now.AddMinutes(1);
            await home.Update(default);

            // No worker can run now. Only requests already in the new home cache can succeed.
            readers.Cancel();
            const string today = "?from=2026-08-01&to=2026-08-01&time-zone=UTC";
            const string past = "?from=2026-07-03&to=2026-07-31&time-zone=UTC";
            await Page("inventory", "?time-zone=UTC");
            foreach (var name in new[] { "messages", "sites", "nights", "tracks" })
            {
                await Page(name, today);
                await Page(name, past);
            }
            await Page("pulse", today);
            await Page("measures", today);
            await Page("activity", today + "&detail=1", "{}");
            var aliases = (await Page("activity", past, "{}")).GetProperty("names");
            Check(aliases.GetProperty("editor").GetString() == "Edit", "the new day starts at six");
            await Page("activity", today + "&detail=1", aliases.GetRawText());
            await Expect("measures", day, 504);
            await Expect("measures", today.Replace("UTC", "Asia%2FTokyo"), 504);
            queries = new Queries(store, default);

            // A worker fails after discovery when a segment is missing its column declarations.
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = codexPath, Pooling = false }.ToString()))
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
            Check(await stopped.Handle("inventory", stoppedRequest) is IStatusCodeHttpResult { StatusCode: 504 }, "service stopped");
        }
        finally
        {
            foreach (var file in temp.EnumerateFiles("*.sqlite", SearchOption.AllDirectories))
                if (file.IsReadOnly) Store.SetReadOnly(file.FullName, false);
            temp.Delete(true);
        }

        Console.WriteLine("PASS: Viz authentication, assets, views and raw data");

        static ClaimsPrincipal User(string owner, string sub = "user") =>
            new(new ClaimsIdentity([new Claim("owner", owner), new Claim("sub", sub)], "test"));

        static ReadRequest Read(string name, string query = "")
        {
            var request = new DefaultHttpContext().Request;
            request.QueryString = new QueryString(query);
            return new(name, request.Query);
        }
    }

    private static void CheckRemote(Store store, long at)
    {
        // Both desktops control each other for 40 ms. Only one should lose that time.
        void Desktop(string id, int start, int end)
        {
            var pointer = store.SegmentPointerFile("facts", "windows");
            if (File.Exists(pointer)) File.Delete(pointer);
            var clock = at + start;
            string path;
            using (var writer = new SegmentStreamWriter(store.Root, DesktopSchema.For("windows"), "fixture", clockUtcMs: () => clock))
            {
                writer.Run(r =>
                {
                    r.WriteState("process", "p", "set", clock, null, new Dictionary<string, object?> { ["app_id"] = "mstsc.exe" });
                    r.WriteState("focus", "", "set", clock, null, new Dictionary<string, object?> { ["process"] = "p" });
                    return r.WriteState("system", "", "set", clock, null, new Dictionary<string, object?> { ["afk_state"] = "active" });
                });
                clock = at + end;
                path = writer.CurrentPath;
            }
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE _segment SET platform='windows',hardware_uuid=$id,machine_guid=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        Desktop("A", 0, 70);
        Desktop("B", 30, 100);
        var view = new ViewRange("2026-07-31", "2026-07-31", TimeZoneInfo.Utc, at + 200);
        var summary = JsonSerializer.SerializeToElement(Activity.Read(store, view, new Dictionary<string, string>(), false));
        Check(summary.GetProperty("days")[0].GetProperty("Apps").GetProperty("mstsc").GetInt64() == 100,
            "reciprocal remote overlap counts once in Viz");
    }

    sealed class HomeClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    sealed class Probe : HttpMessageHandler
    {
        internal HttpStatusCode Api = HttpStatusCode.Unauthorized;
        internal Uri Login = new("https://login.example.org/authorize");
        internal string Health = "ok";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(request.RequestUri!.AbsolutePath switch
            {
                "/healthz" => new HttpResponseMessage { Content = new StringContent(Health) },
                "/api/inventory" => new HttpResponseMessage(Api),
                "/" => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = Login } },
                _ => throw new Exception(request.RequestUri.ToString())
            });
    }
}
