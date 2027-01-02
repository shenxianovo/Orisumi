using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;
using Orisumi.Query;
using Orisumi.Viz;

internal static class PlacesChecks
{
    private const long Minute = 60_000;
    private static readonly long Six = DateTimeOffset.Parse("2026-12-21T06:00:00Z").ToUnixTimeMilliseconds();
    private static readonly (double Lat, double Lon) A = (30.5400, 114.3600), B = (30.5400, 114.3700), C = (30.5000, 114.3000), D = (39.9000, 116.4000);

    internal static async Task Run()
    {
        static Event<LocationQuery.Fix> At(double hour, (double Lat, double Lon) p, double off = 0, double accuracy = 40) =>
            new(Six + (long)(hour * 60) * Minute, new(p.Lat + off / 111_000, p.Lon, accuracy));
        static IEnumerable<Event<LocationQuery.Fix>> Stay(double from, double to, (double Lat, double Lon) p) =>
            Enumerable.Range(0, (int)((to - from) * 5) + 1).Select(i => At(from + i * 0.2, p, i % 2 * 30));
        static Places.All Work(IEnumerable<Event<LocationQuery.Fix>> fixes, Places.Name[]? names = null, params Interval<string>[] wifi) =>
            Places.Work(fixes.ToArray(), wifi, names ?? []);

        var day = Work([.. Stay(0, 3, A), At(3.1, (30.54, 114.365)), .. Stay(3.4, 6, B), .. Stay(6.4, 9, A)]);
        Check(day.Places.Length == 2 && day.Stays.Select(s => s.Place).SequenceEqual([0, 1, 0]) && day.Places[0].Name == "地点 1", "a place seen again keeps its number");
        Check(day.Ways.Length == 2 && day.Ways[0].Length == 3, "a way runs from stay to stay over what was noted between");
        var slip = Work([.. Stay(0, 2, A), At(2.2, C), .. Stay(2.4, 4, A)]);
        Check(slip.Stays.Length == 1 && slip.Places.Length == 1 && slip.Ways.Length == 0, "one fix elsewhere is a slip");
        Check(Work([.. Stay(0, 2, A), .. Stay(9, 11, A)]) is { Stays.Length: 1 } && Work([.. Stay(0, 2, A), .. Stay(11, 13, A)]) is { Stays.Length: 2, Ways.Length: 0 },
            "a night of silence is a stay, a longer one is unknown");
        Check(Work([.. Stay(0, 2, A), .. Stay(5, 7, B)]).Ways.Length == 0 && Work([.. Stay(0, 2, A), .. Stay(7, 9, D)]).Ways.Length == 1,
            "silence breaks a way, except when one came too far");
        Check(Work([.. Stay(0, 2, A), .. Stay(7 * 24, 7 * 24 + 2, D)]).Ways.Length == 0, "nor after a week");
        var vague = Work([.. Stay(0, 2, A), At(8, A, 3000, 2000), .. Stay(9, 11, B)]);
        Check(vague.Stays.Length == 2 && vague.Stays[0].B == At(2, A).At, "a vague fix after hours of silence does not keep one there");
        Check(Work([.. Stay(0, 1, A), At(1.2, A, 300, 200), .. Stay(1.4, 3, A)]).Stays.Length == 1, "a vague one in between does no harm");
        Check(Work([]) is { Places.Length: 0, Stays.Length: 0, Ways.Length: 0 }, "no fixes");

        var both = Stay(0, 3, A).Concat(Stay(3.4, 6, B)).ToArray();
        Interval<string>[] wifi = [new(Six, Six + 400 * Minute, "campus")];
        Check(Work(both, null, wifi).Places.Select(p => p.Name).SequenceEqual(["campus", "campus 2"]), "one network at two places");
        var named = Work(both, [new("宿舍", A.Lat, A.Lon)], wifi).Places;
        Check(named[0] is { Name: "宿舍", Given: true } && named[1] is { Name: "campus", Given: false }, "a given name goes first");
        Check(Work(both, [new("校园", A.Lat, A.Lon), new("校园", B.Lat, B.Lon)]).Stays.All(s => s.Place == 0), "the same name side by side is one place");
        (double Lat, double Lon) Off(double metres) => (A.Lat + metres / 111_195, A.Lon);
        var row = Work([.. Stay(0, 2, A), .. Stay(3, 5, Off(700)), .. Stay(6, 8, Off(1400))], [new("校园", A.Lat, A.Lon), new("校园", Off(700).Lat, A.Lon), new("校园", Off(1400).Lat, A.Lon)]);
        Check(row.Stays.All(s => s.Place == 0), "nor does a third one fall out");
        var beside = Work([.. Stay(0, 2, A), .. Stay(3, 5, Off(130))], [new("宿舍", A.Lat, A.Lon)]);
        Check(beside.Places.Length == 2 && beside.Places[0].Given && !beside.Places[1].Given, "a name is not its neighbour's");

        var temp = Directory.CreateTempSubdirectory();
        try { await Service(temp.FullName, Stay(20, 26, A).Concat(Stay(26.4, 28, B)).ToArray()); }
        finally { temp.Delete(true); }
        Console.WriteLine("PASS: places");
    }

    private static async Task Service(string root, Event<LocationQuery.Fix>[] fixes)
    {
        var store = new Store(Path.Combine(root, "store"));
        var clock = fixes[^1].At + Minute;
        using (var writer = new SegmentStreamWriter(store.Root, AndroidSchema.Schema, "fixture", clockUtcMs: () => clock))
            writer.Run(r =>
            {
                // Joined before one came, and only noted when it changes.
                foreach (var (at, ssid) in new[] { (-3, "guest"), (1, "home") })
                    r.WriteState("wifi", "", "set", fixes[0].At + at * Minute, null, new Dictionary<string, object?> { ["ssid"] = ssid });
                long seq = 0;
                foreach (var (f, i) in fixes.Select((f, i) => (f, i)))
                    foreach (var mock in new[] { 0, 1 })
                        seq = r.WriteEvent("location", f.At + 1000, new Dictionary<string, object?>
                        {
                            ["fixed_at"] = f.At, ["elapsed_realtime_ns"] = (i * 2 + mock + 1) * 1_000_000L, ["provider"] = "fused", ["trigger"] = "poll",
                            ["latitude"] = f.Value.Latitude + mock, ["longitude"] = f.Value.Longitude, ["accuracy_m"] = f.Value.AccuracyM, ["is_mock"] = mock
                        });
                return seq;
            });

        var names = Path.Combine(root, "config", "places.json");
        var (own, shared) = (new Queries(store, default, true, names), new Queries(store, default));
        static async Task<IResult> Ask(Queries queries, string name, string query, string? body = null)
        {
            var request = new DefaultHttpContext().Request;
            request.Method = body == null ? "GET" : "POST";
            if (body != null)
            {
                request.ContentType = "application/json";
                request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
                request.ContentLength = request.Body.Length;
            }
            request.QueryString = new QueryString(query);
            return await queries.Handle(name, request);
        }
        static async Task<JsonElement> Read(Queries queries, string name, string date) =>
            JsonElement.Parse(((FileContentHttpResult)await Ask(queries, name, $"?from={date}&to={date}&time-zone=UTC")).FileContents.Span);

        var (first, second) = (await Read(own, "places", "2026-12-21"), await Read(own, "places", "2026-12-22"));
        Check(first.GetProperty("stays").GetArrayLength() == 1 && second.GetProperty("stays").GetArrayLength() == 2 &&
            first.GetProperty("stays")[0].GetProperty("a").GetInt64() == second.GetProperty("stays")[0].GetProperty("a").GetInt64(), "a stay over 06:00 belongs to both days");
        Check(first.GetProperty("places").GetArrayLength() == 1 && first.GetProperty("places")[0].GetProperty("name").GetString() == "home", "named by its network, mock fixes left out");
        Check((await Read(own, "places", "2026-12-01")).GetProperty("stays").GetArrayLength() == 0, "a day without fixes");

        var name = JsonSerializer.Serialize(new { text = " 家 ", lat = A.Lat, lon = A.Lon });
        Check(await Ask(shared, "places", "", name) is IStatusCodeHttpResult { StatusCode: 404 } && !(await Read(shared, "places", "2026-12-21")).GetProperty("writable").GetBoolean(),
            "no names where the page is shared");
        foreach (var bad in new[] { "{", JsonSerializer.Serialize(new { text = new string('x', 41), lat = 0, lon = 0 }) })
            Check(await Ask(own, "places", "", bad) is IStatusCodeHttpResult { StatusCode: 400 }, "a bad name");
        await Ask(own, "places", "", name);
        var lane = (await Read(own, "tracks", "2026-12-21")).GetProperty("places");
        Check((await Read(own, "places", "2026-12-21")).GetProperty("places")[0].GetProperty("given").GetBoolean() &&
            lane.GetArrayLength() == 1 && lane[0].GetProperty("text").GetString() == "家", "a given name shows at once, on the lane as well");
        var next = (await Read(own, "tracks", "2026-12-22")).GetProperty("places");
        Check(next.GetArrayLength() == 2 && next[0].GetProperty("at").GetInt64() == lane[0].GetProperty("end").GetInt64() &&
            next[0].GetProperty("at").GetInt64() == Six + 1440 * Minute, "the lane cuts a night at 06:00");
        await Ask(own, "places", "", name.Replace("\\u5BB6", "").Replace("家", ""));
        Check((await Read(own, "places", "2026-12-21")).GetProperty("places")[0].GetProperty("name").GetString() == "home", "an empty name takes it back");
    }
}
