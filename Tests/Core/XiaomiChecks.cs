using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Collectors.Xiaomi;
using Orisumi.Core;
using Orisumi.Query;
using Orisumi.Cli;

internal static class XiaomiChecks
{
    internal static async Task Run()
    {
        static JsonElement Json(string text) => JsonElement.Parse(text);

        foreach (var config in new[]
        {
            """{"from":"2026-12-18","form":"typo"}""",
            """{"from":"2026-12-18","from":"2026-12-19"}"""
        })
        {
            try
            {
                Settings.Parse(System.Text.Encoding.UTF8.GetBytes(config));
                throw new Exception($"xiaomi.json accepted an invalid config: {config}");
            }
            catch (JsonException) { }
        }
        Check(Settings.Parse("""{"from":"2026-12-18"}"""u8).From == new DateOnly(2026, 12, 18), "valid Xiaomi settings");
        Check(JsonSerializer.Deserialize("""{"from":1,"through":2,"reconciled":3,"future":4}""", XiaomiJson.Default.Cursor)
            == new Cursor(1, 2, 3), "cursor tolerates additional fields");

        var boundary = DateTimeOffset.Parse("2026-12-17T16:00:00Z");
        var date = XiaomiCollector.BeijingDate(boundary);
        Check(date == new DateOnly(2026, 12, 18) && XiaomiCollector.BeijingDate(boundary.AddTicks(-1)) == date.AddDays(-1) &&
            XiaomiCollector.Midnight(date) == boundary, "login and polling agree on Beijing midnight");

        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var form = Cloud.Sign(Cloud.Fitness, """{"key":"steps"}""", new byte[12], key);
        Check(form["data"] == "zUo7iUnRxtks1Z4OGXYe" && form["signature"] == "2V2duaPibFfOS2pBNbkO6PZFqEI=", "wire format");
        foreach (var url in new[] { "http://account.xiaomi.com/", "https://hlth.io.mi.com.example.org", "https://example.org" })
        {
            try { Login.XiaomiUrl(Json(JsonValue.Create(url)!.ToJsonString())); throw new Exception("redirect escaped Xiaomi"); }
            catch (InvalidDataException) { }
        }

        const long start = 1797523200;
        var sample = Json("""{"key":"heart_rate","sid":"A","time":1797523440,"zone_offset":28800,"zone_name":"Asia/Shanghai","update_time":1797523445,"value":"{\"bpm\":88}"}""");
        var second = Json("""{"key":"heart_rate","sid":"B","time":1797523440,"value":{"bpm":91}}""");
        var correction = Json("""{"key":"heart_rate","sid":"A","time":1797523440,"update_time":1797523446,"value":{"bpm":87}}""");
        var delayed = Json("""{"key":"heart_rate","sid":"A","time":1797523260,"value":{"bpm":99},"new_field":"private-value"}""");
        var temp = Directory.CreateTempSubdirectory("orisumi-xiaomi-");
        try
        {
            var store = new Store(temp.FullName);
            var time = DateTimeOffset.Parse("2026-12-18T10:00:00Z");
            var account = new string('a', 64);
            SegmentStreamWriter Open() => new(store.Root, XiaomiSchema.Schema, "test", clockUtcMs: () => time.ToUnixTimeMilliseconds());
            Task Pull(SegmentStreamWriter writer, long now, params JsonElement[] records) =>
                XiaomiCollector.Pull(writer, account, "heart_rate", start, now, (_, _, _, _) => Task.FromResult(new Batch(records.ToList())), default);

            using (var writer = Open())
            {
                await Pull(writer, start + 300, sample, sample, second);
                await Pull(writer, start + 350, sample, second);
                var previous = writer.Run(r => r.GetProgress(account + ":heart_rate"));
                await Pull(writer, start + 360, correction, Json("""{"time":123}"""));
                Check(previous == writer.Run(r => r.GetProgress(account + ":heart_rate")), "broken response cannot advance cursor");
                var truncated = new Pages([Page(1, "abc", correction), Page(1, "abc")]);
                using var client = new HttpClient(truncated);
                var api = new Cloud(client, new(account, "test=session", "AQID"));
                await XiaomiCollector.Pull(writer, account, "heart_rate", start, start + 365, api.Fetch, default);
                Check(previous == writer.Run(r => r.GetProgress(account + ":heart_rate")), "incomplete pagination cannot advance cursor");
                Check(!await XiaomiCollector.Pull(writer, account, "steps", start, start + 370,
                    (_, _, _, _) => throw new ServiceError("501"), default), "one service error is isolated");
                Check(writer.Run(r => r.GetProgress(account + ":steps")) == null, "failed key has no progress");
                using var rejected = new HttpClient(new Pages([], HttpStatusCode.Unauthorized));
                try
                {
                    await XiaomiCollector.Pull(writer, account, "steps", start, start + 370,
                        new Cloud(rejected, new(account, "test=session", "AQID")).Fetch, default);
                    throw new Exception("401 should stop the authenticated round");
                }
                catch (LoginRequired) { }
                Check(await XiaomiCollector.Pull(writer, account, "spo2", start, start + 370,
                    (_, _, _, _) => Task.FromResult(new Batch([])), default), "other metrics still advance");
            }
            time = time.AddMonths(1);
            using (var writer = Open())
            {
                var pages = new Pages([Page(true, "next", delayed, sample),
                    Page(false, null, correction, second)]);
                using var client = new HttpClient(pages);
                var api = new Cloud(client, new(account, "test=session", "AQID"));
                await XiaomiCollector.Pull(writer, account, "heart_rate", start, start + 420, api.Fetch, default);
                await Pull(writer, start + 440, correction, delayed, second);
                await Pull(writer, start + 460, sample);
            }
            var stream = FactStream.Read(store, "xiaomi").Single();
            Check(stream.Paths.Length == 2, "month rollover");
            Check(stream.Paths.All(p => SegmentChecker.Check(p).Valid), "valid segments");
            var facts = SegmentRows.Read(stream.Paths, "SELECT content FROM sample ORDER BY seq").Select(r => r.GetString(0)).ToArray();
            Check(facts.Length == 4 && facts[^1].Contains("87"), "late record, correction, independent sources and replay across restart");
            var diagnostics = SegmentRows.Read(stream.Paths, "SELECT evidence,detail FROM _coverage")
                .Select(r => (Evidence: r.GetString(0), Detail: r.GetString(1))).ToArray();
            Check(diagnostics.Any(d => d.Evidence == "schema_broken") && diagnostics.Any(d => d.Evidence == "read_failed") &&
                diagnostics.Any(d => d.Evidence == "unknown_field") && diagnostics.All(d => !d.Detail.Contains("private-value")), "drift without values");
            var range = new QueryRange(TimeZoneInfo.Utc, start * 1000, (start + 600) * 1000);
            var events = EventQuery.Read(store, range, ["xiaomi"], ["heart_rate"], null).ToArray();
            Check(events.Length == 3 && events.All(e => e.Ref != null) &&
                events.Count(e => e.At == 1797523440000) == 2 &&
                events.Any(e => e.Data["value"]!["bpm"]!.GetValue<int>() == 87) && events.All(e => !e.Summary.Contains("88")),
                "events use source time, latest revision per SID and ref");
            var rates = XiaomiQuery.HeartRate(store, range).ToArray();
            Check(rates.GroupBy(s => s.Value.Source).Count() == 2, "a revision time does not change sensor identity");
            Check(rates.Length == events.Length && rates.Where(s => s.At == 1797523440000).Select(s => s.Value.Bpm)
                .Order().SequenceEqual([87L, 91L]) && rates.All(s => events.Any(e => e.Ref == s.Stamp!.Ref.ToString())),
                "heart rate uses the same revision and keeps independent sensors and refs");
            // A 09:15 sample arrives after the 10:27 poll. Asking Xiaomi from 08:27 skips the entire 08:00 block.
            var block = start + 8 * 3600;
            var late = block + 75 * 60;
            var poll = block + 2 * 3600 + 27 * 60;
            static JsonElement Timed(long time) =>
                Json(new JsonObject { ["time"] = time, ["value"] = new JsonObject { ["time"] = time } }.ToJsonString());
            var row = Timed(late);
            using (var writer = Open())
            foreach (var metric in new[] { "heart_rate", "spo2", "stress", "steps", "calories", "intensity" })
            {
                Task<bool> Read(long now) => XiaomiCollector.Pull(writer, account, metric, start, now,
                    (_, first, last, _) => Task.FromResult(new Batch(first <= block && last > poll ? [row] : [])), default);
                Check(await Read(poll) && await Read(poll + 180) && await Read(poll + 360), "poll " + metric);
                Check(SegmentRows.Read(stream.Paths, "SELECT metric FROM sample WHERE sampled_at=$from", late * 1000)
                    .Count(r => r.GetString(0) == metric) == 1, "recover late two-hour block once: " + metric);
            }
            // A week later, 09:15 is still in range but the 08:00 revision slot has already been reused.
            var through = block + 7 * 86400 + 3600;
            using (var writer = Open())
            {
                Task<bool> Reconcile(long now) => XiaomiCollector.Pull(writer, account, "hrv", start, now,
                    (_, first, last, _) =>
                    {
                        Check(first % 7200 == 0 && last - first < 86400, "aligned fitness pages of at most a day");
                        var times = new[] { block, through }.Where(t => first <= t && t <= last).ToList();
                        if (now > through && first <= block && block <= last) times.Add(late);
                        return Task.FromResult(new Batch(times.Select(Timed).ToList()));
                    }, default);
                Check(await Reconcile(through) && await Reconcile(through + 21600), "reconcile fitness");
            }
            Check(SegmentRows.Read(stream.Paths, "SELECT sampled_at FROM sample WHERE metric='hrv' ORDER BY sampled_at")
                .Select(r => r.GetInt64(0)).SequenceEqual([block * 1000, late * 1000, through * 1000]),
                "recover inside the boundary block without replaying the expired hour");
            var sport = Json("""{"key":"running","time":1797523440,"value":{"duration":123}}""");
            var prior = Json("""{"key":"walking","time":1796915040,"value":{"duration":456}}""");
            var calls = new List<(long First, long Last)>();
            Task<Batch> Sports(string metric, long first, long last, CancellationToken _)
            {
                calls.Add((first, last));
                Check(metric == "sport" && first <= last && last - first < 86400, "bounded requests");
                return Task.FromResult(new Batch(new[] { sport, prior }.Where(row =>
                    row.GetProperty("time").GetInt64() is var at && first <= at && at <= last).ToList()));
            }
            using (var writer = Open())
            {
                var earlier = start - 169 * 3600;
                await XiaomiCollector.Pull(writer, account, "sport", start, start + 300, Sports, default);
                calls.Clear();
                await XiaomiCollector.Pull(writer, account, "sport", earlier, start + 400, Sports, default);
                Check(calls[0] == (start, start + 400) && calls[^1].First == earlier &&
                    calls.Zip(calls.Skip(1)).All(pair => pair.First.First == pair.Second.Last + 1), "contiguous history extension");
                calls.Clear();
                await XiaomiCollector.Pull(writer, account, "sport", earlier, start + 500, Sports, default);
                Check(calls.Count == 1 && calls[0].First == start + 401 - 7200, "only short lookback on next poll");
                calls.Clear();
                await XiaomiCollector.Pull(writer, account, "sport", earlier, start + 23000, Sports, default);
                Check(calls[0].First == start + 501 - 7 * 86400 && calls[^1].Last == start + 23000, "weekly reconciliation");
            }
            var sports = SegmentRows.Read(stream.Paths, "SELECT sport_key FROM sample WHERE metric='sport' ORDER BY seq")
                .Select(r => r.GetString(0)).ToArray();
            Check(sports.SequenceEqual(["running", "walking"]), "old backfill preserves current hour slot and sport keys");
            // In bed 23:00, up 01:30: filed under 01:30 of the second day, read as a span on both.
            var midnight = start + 86400 - start % 86400;
            var night = Json($$"""
                {"key":"sleep","sid":"A","time":{{midnight + 5400}},"value":{"bedtime":{{midnight - 3600}},"wake_up_time":{{midnight + 5400}},"items":[
                {"start_time":{{midnight - 3600}},"end_time":{{midnight + 600}},"state":3},{"start_time":{{midnight + 600}},"end_time":{{midnight + 5400}},"state":2}]} }
                """);
            using (var writer = Open())
                await XiaomiCollector.Pull(writer, account, "sleep", midnight, midnight + 6000,
                    (_, _, _, _) => Task.FromResult(new Batch([night])), default);
            EventEntry[] Sleep(long first, long last) =>
                EventQuery.Read(store, new(TimeZoneInfo.Utc, first * 1000, last * 1000), ["xiaomi"], ["sleep"], null).ToArray();
            var evening = Sleep(midnight - 86400, midnight).Single();
            var morning = Sleep(midnight, midnight + 86400).Single();
            Check((evening.At, evening.End) == ((midnight - 3600) * 1000, midnight * 1000) &&
                (morning.At, morning.End) == (midnight * 1000, (midnight + 5400) * 1000), "a night is a span cut at the range");
            Check(new[] { evening, morning }.All(e => e.Data["stages"]!.AsArray().Select(s => s!["stage"]!.GetValue<string>()).SequenceEqual(["light", "deep"])),
                "both days carry every named stage");
            Check(Sleep(midnight - 86400, midnight - 3600).Length == 0 && Sleep(midnight + 5400, midnight + 86400).Length == 0, "no night outside its span");
            var episode = XiaomiQuery.Sleep(store, new(TimeZoneInfo.Utc, midnight * 1000, (midnight + 60) * 1000)).Single();
            Check(episode.Start == (midnight - 3600) * 1000 && episode.End == (midnight + 5400) * 1000 &&
                episode.Stamp!.Ref.ToString() == evening.Ref && episode.Value.Stages.Select(s => s.Value).SequenceEqual(["light", "deep"]),
                "the typed episode retains the full source boundaries and stages across midnight");
            // Xiaomi reports a night again while it goes on: bedtime stays, waking and the filing time move. The first report is
            // before midnight, a second sleep after getting up is a night of its own.
            var third = midnight + 2 * 86400;
            JsonElement Report(long bedtime, long wake, bool open) => Json($$"""
                {"key":"sleep","sid":"A","time":{{wake}},"update_time":{{wake}},"value":{"bedtime":{{bedtime}},"wake_up_time":{{wake}},"is_uncomplete":{{(open ? "true" : "false")}},"items":[
                {"start_time":{{bedtime}},"end_time":{{wake}},"state":3}]} }
                """);
            var reports = new[]
            {
                Report(third - 7200, third - 1800, true), Report(third - 7200, third + 5400, true), Report(third - 7200, third + 10800, false),
                Report(third + 18000, third + 28800, false)
            };
            using (var writer = Open())
                await XiaomiCollector.Pull(writer, account, "sleep", third - 7200, third + 30000,
                    (_, first, last, _) => Task.FromResult(new Batch(reports.Where(r => r.GetProperty("time").GetInt64() is var at && first <= at && at <= last).ToList())), default);
            Check(SegmentRows.Read(stream.Paths, "SELECT sampled_at FROM sample WHERE metric='sleep' AND sampled_at>=$from", (third - 7200) * 1000).Count() == 4,
                "every report of a night is kept");
            Check(Sleep(third - 86400, third + 86400).Select(e => (e.At, e.End)).SequenceEqual(
                [((third - 7200) * 1000, (third + 10800) * 1000), ((third + 18000) * 1000, (third + 28800) * 1000)]),
                "a night reported again while it goes on is one night, a second sleep another");
            Check(Sleep(third - 86400, third).Single() is { } before && (before.At, before.End) == ((third - 7200) * 1000, third * 1000) &&
                !before.Data["value"]!["is_uncomplete"]!.GetValue<bool>(), "the range before midnight reads the last report");
            var separate = XiaomiQuery.Sleep(store, new(TimeZoneInfo.Utc, (third - 86400) * 1000, (third + 86400) * 1000)).ToArray();
            Check(separate.Length == 2 && separate[0].End == (third + 10800) * 1000 &&
                separate.GroupByGap(TimeSpan.FromHours(1)).Count() == 2 &&
                separate.GroupByGap(TimeSpan.FromHours(3)).Single().CoveredMilliseconds() == 8 * 3_600_000L,
                "the consumer can group corrected episodes without counting the two-hour gap");
            long Nights(long first) => DayQuery.Read(store,
                    new DayRange(DateOnly.FromDateTime(DateTime.UnixEpoch.AddSeconds(first)), TimeZoneInfo.Utc, first * 1000, (first + 86400) * 1000))
                .Accounts.SingleOrDefault(a => a.Source == "xiaomi")?.Activities.GetValueOrDefault("sleep") ?? 0;
            Check((Nights(third - 86400), Nights(third)) == (0, 2), "day counts a night once, on the day of waking");
            // Two caches, both writing the same service revision at different observation times.
            var at = range.To + 100;
            var sensorRange = new QueryRange(TimeZoneInfo.Utc, at, at + 100);
            long Measurement(SegmentRound r, string metric, string sid, long observed, int value) =>
                r.WriteEvent("sample", observed, new Dictionary<string, object?>
                {
                    ["account"] = account, ["metric"] = metric, ["sid"] = sid, ["sampled_at"] = at, ["updated_at"] = at,
                    ["content"] = new JsonObject { [metric == "steps" ? "steps" : "bpm"] = value }.ToJsonString()
                });
            using (var writer = Open())
                writer.Run(r =>
                {
                    Measurement(r, "heart_rate", "A", at + 1, 85);
                    Measurement(r, "steps", "A", at + 1, 4);
                    return Measurement(r, "steps", "B", at + 2, 9);
                });
            File.Delete(store.SegmentPointerFile("facts", "xiaomi"));
            string peerPath, peerId;
            using (var peer = Open())
            {
                peerPath = peer.CurrentPath;
                peerId = peer.StreamId;
                peer.Run(r =>
                {
                    Measurement(r, "heart_rate", "A", at + 3, 79);
                    Measurement(r, "heart_rate", "A", at + 3, 80);
                    Measurement(r, "heart_rate", "A", at + 2, 99);
                    Measurement(r, "heart_rate", "B", at + 1, 95);
                    return Measurement(r, "steps", "A", at + 1, 6);
                });
            }
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = peerPath, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    UPDATE _segment SET platform='windows',hardware_uuid='test-peer',machine_guid='test-peer';
                    UPDATE _runs SET host_json='{"hostName":"health-peer"}'
                    """;
                cmd.ExecuteNonQuery();
            }
            var readings = XiaomiQuery.HeartRate(store, sensorRange).ToArray();
            Check(readings.Length == 2 && readings.All(s => s.Value.Source.Device == null) &&
                readings.Single(s => s.Value.Source.Sid == "A").Value.Bpm == 80 &&
                readings.Single(s => s.Value.Source.Sid == "B").Value.Bpm == 95, "heart rate merges devices by SID and observed time before seq");
            var expectedSteps = string.CompareOrdinal(peerId, stream.Id) > 0 ? 6 : 4;
            var steps = XiaomiQuery.Steps(store, sensorRange).ToDictionary(s => s.Value.Source.Sid!);
            Check(steps.Count == 2 && steps["A"].Value.Steps == expectedSteps && steps["B"].Value.Steps == 9,
                "step streams tie on service and observation times, retain different SIDs");
            var mergedEvents = EventQuery.Read(store, sensorRange, ["xiaomi"], ["heart_rate", "steps"], null).ToArray();
            Check(mergedEvents.Length == 4 && mergedEvents.All(e => e.Device == null), "health events are global per source account");
            var pulse = mergedEvents.Single(e => e.Kind == "heart_rate" && e.Data["sid"]!.GetValue<string>() == "A");
            var winning = readings.Single(s => s.Value.Source.Sid == "A").Stamp!;
            Check(pulse.Ref == winning.Ref.ToString() && pulse.ObservedBy.Count == 2 &&
                pulse.ObservedBy.Select(o => o.Device).Distinct().Count() == 2 &&
                pulse.ObservedBy.Select(o => o.Ref).SequenceEqual(winning.Observations.Take(2).Select(o => o.Ref.ToString())) &&
                winning.Observations.Select(o => o.At).SequenceEqual([at + 1, at + 2, at + 3, at + 3]),
                "heart rate preserves all revisions and outputs only the first reference per observer");
            foreach (var overview in new[] { false, true })
            {
                var report = DayQuery.Read(store, sensorRange, overview);
                var health = report.Accounts.Single(a => a.Source == "xiaomi");
                Check(health.Account == account && health.Activities["heart_rate"] == 2 && health.Activities["steps"] == 2 &&
                    report.Devices.All(d => !d.Rows.ContainsKey("xiaomi")), "one daily count per health sample under its account");
            }
            Console.WriteLine("PASS: Xiaomi protocol, paging, recovery, drift, rollover, backfill, auth and query");
        }
        finally { temp.Delete(true); }
    }

    private static JsonObject Page(JsonNode more, string? next, params JsonElement[] items)
    {
        var page = new JsonObject { ["has_more"] = more, ["data_list"] = new JsonArray([.. items.Select(item => JsonObject.Create(item))]) };
        if (next != null) page["next_key"] = next;
        return page;
    }

    sealed class Pages(JsonObject[] pages, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        private int index;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (status != HttpStatusCode.OK) return new(status);
            var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(token));
            var key = SHA256.HashData([1, 2, 3, .. Convert.FromBase64String(form["_nonce"]!)]);
            var bytes = Convert.FromBase64String(form["data"]!);
            Cloud.Transform(bytes, key);
            using var data = JsonDocument.Parse(bytes);
            if (index > 0 && !data.RootElement.TryGetProperty("next_key", out _)) throw new Exception("missing cursor");
            bytes = System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["code"] = 0, ["result"] = pages[index++] }.ToJsonString());
            Cloud.Transform(bytes, key);
            return new(HttpStatusCode.OK) { Content = new StringContent(Convert.ToBase64String(bytes)) };
        }
    }
}
