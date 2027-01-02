using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Orisumi.Viz;

internal static class MapChecks
{
    internal static async Task Run()
    {
        // PMTiles v3, section 4.1
        Check(PmTiles.Id(new(0, 0, 0)) == 0 && PmTiles.Id(new(1, 1, 0)) == 4 &&
            PmTiles.Id(new(12, 3423, 1763)) == 19078479, "Hilbert tile IDs");
        var entries = PmTiles.Decode([3, 5, 37, 27, 3, 1, 0, 42, 130, 1, 9, 186, 10, 0, 1]);
        Check(PmTiles.Find(entries, 7) is { Offset: 1337, Length: 42 } && PmTiles.Find(entries, 8) == null &&
            PmTiles.Find(entries, 42) is { Offset: 1379, Length: 130 } &&
            PmTiles.Find(entries, 99) is { Id: 69, Run: 0, Offset: 0 }, "PMTiles ranges, deltas and leaves");

        var tile = new byte[] { 26, 25, 10, 5, 119, 97, 116, 101, 114, 18, 16, 24, 3, 34, 12,
            9, 4, 6, 18, 8, 0, 0, 5, 15, 9, 1, 2 };
        Mvt.Feature? shape = null;
        Mvt.Read(tile, false, f => shape = f);
        Check(shape is { Type: 3, Paths.Count: 2 } && shape.Paths[0].SequenceEqual([(2, 3), (6, 3), (6, 0), (2, 3)])
            && shape.Paths[1][0] == (5, 1), "MVT ClosePath must not move the delta cursor");

        Check(Terrarium.Decode(Png()).SequenceEqual(Enumerable.Repeat(new float[] { 10, 30 }, 5).SelectMany(a => a)),
            "PNG None, Sub, Up, Average, Paeth");

        var wuhan = new Spot(30.545, 114.30, 1800000);
        var near = new Spot(30.55, 114.31, wuhan.Ms);
        var other = new Spot(30.55, 114.39, wuhan.Ms);
        var far = new Spot(39.9, 116.4, wuhan.Ms);
        var plans = Maps.Plan([wuhan, near, other]);
        var city = plans.Single(s => s.Kind == "city");
        var center = MapPoint.From(30.5, 114.25);
        Check(city.E == center.E && city.N == center.N && city.Contains(MapPoint.From(other.Lat, other.Lon), 5000)
            && plans.Count(s => s.Kind == "street") == 2, "whole city, two street sheets");
        Check(plans.SequenceEqual(Maps.Plan([other, near, wuhan])) &&
            Maps.Plan([near, wuhan]).Single(s => s.Kind == "street").N == MapPoint.From(30.55, 114.3).N,
            "ordered ties and street grid");
        var trip = Maps.Plan([wuhan, far]);
        Check(trip.Count(s => s.Kind == "city") == 2 && trip[0].W > plans[0].W &&
            trip[0].Contains(MapPoint.From(far.Lat, far.Lon)) && Maps.Plan([wuhan with { Ms = 1799999 }]).Length == 1,
            "travel and minimum stay");
        Check(Maps.Plan([new(30.49, 114.49, 1)])[0] == Maps.Plan([new(30.51, 114.51, 1)])[0], "what is fetched tells no more than the city");
        MapPoint[] corner = [new(0, 0), new(30, 0), new(30, 10), new(10, 10), new(10, 30), new(0, 30)];
        var house = new MapBake.Building(corner, null);
        Check(house.Holds(house.Middle) && new MapBake.Building([new(0, 0), new(20, 0), new(20, 10), new(0, 10)], null).Middle == new MapPoint(10, 5), "the middle of a house is in it");
        await Cache(wuhan, other, city);
        Console.WriteLine("PASS: offline maps");
    }

    private static byte[] Png()
    {
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        void Chunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            png.Write(length);
            png.Write(type);
            png.Write(data);
            png.Write([0, 0, 0, 0]);
        }
        Chunk("IHDR"u8, [0, 0, 0, 2, 0, 0, 0, 5, 8, 2, 0, 0, 0]);
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionMode.Compress, true))
            z.Write([0, 128, 10, 0, 128, 30, 0,
                     1, 128, 10, 0, 0, 20, 0,
                     2, 0, 0, 0, 0, 0, 0,
                     3, 64, 5, 0, 0, 10, 0,
                     4, 0, 0, 0, 0, 0, 0]);
        Chunk("IDAT"u8, compressed.ToArray());
        Chunk("IEND"u8, []);
        return png.ToArray();
    }

    private static async Task Cache(Spot a, Spot b, SheetPlan city)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var probe = new Probe();
            using var http = new HttpClient(probe);
            var maps = new Maps(temp.FullName, http, default);
            var key = Maps.Plan([a])[0].Key;
            File.WriteAllText(Path.Combine(temp.FullName, key + ".json"), "{");
            Check(maps.Read([a]) is { Sheets.Length: 0, Progress: 0 } && maps.File(key + ".json") == null,
                "unpublished half sheet");
            var failed = await Finish(maps, [a]);
            var cooldown = maps.Read([a]);
            Check(failed.Error != null && probe.Requests.Count == 3 && cooldown.Error == failed.Error &&
                cooldown.Progress == null, "bounded retries and cooldown");
            probe.Fail = false;
            maps = new Maps(temp.FullName, http, default);
            var ready = await Finish(maps, [a]);
            Check(ready is { Error: null, Sheets.Length: 3 } && maps.File(key + ".json") != null &&
                maps.File(key + ".bin") != null && maps.File("../" + key + ".json") == null &&
                maps.File(key + ".ready") == null, "published map files only");
            var requested = probe.Requests.Where(p => p.Contains("/13/")).ToHashSet();
            Check(requested.SetEquals(city.Tiles(13).Select(t => $"/elevation-tiles-prod/terrarium/13/{t.X}/{t.Y}.png")),
                "request high resolution for the entire city");
            int n = probe.Requests.Count;
            var again = await Finish(new Maps(temp.FullName, http, default), [a, b]);
            Check(again is { Error: null, Sheets.Length: 4 } && probe.Requests.Count == n &&
                again.Sheets.Contains(ready.Sheets.Single(s => s.Kind == "city")), "new street uses local city");
            var (path, version) = maps.Open(key + ".json")!.Value;
            Check(path == maps.File(key + ".json") && version == ready.Sheets.Single(s => s.Key == key).Version, "a file by its version");
            // A broken tile fails once and is fetched again. Meanwhile another service may hold the folder.
            var tile = Directory.GetFiles(Path.Combine(temp.FullName, "d"), "11-*").First();
            File.WriteAllText(tile, "<html>");
            foreach (var f in Directory.GetFiles(temp.FullName, "street-*.ready")) File.Delete(f);
            using (File.Open(Path.Combine(temp.FullName, "lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(await Finish(new Maps(temp.FullName, http, default), [a]) is { Error: null, Sheets.Length: 2 } && probe.Requests.Count == n, "one service at a time");
            foreach (var f in Directory.GetFiles(temp.FullName, "city-*.ready")) File.Delete(f);
            Check((await Finish(new Maps(temp.FullName, http, default), [a])).Error != null && !File.Exists(tile) &&
                await Finish(new Maps(temp.FullName, http, default), [a]) is { Error: null, Sheets.Length: 3 }, "a broken tile is fetched again");
            File.WriteAllText(maps.File(key + ".json")!, "{");
            Check(maps.File(key + ".json") == null && maps.File(key + ".bin") == null,
                "a truncated sheet invalidates both files");
        }
        finally { DeleteFixture(temp); }
    }

    private static async Task<MapState> Finish(Maps maps, Spot[] spots)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var state = maps.Read(spots);
            if (state.Progress == null) return state;
            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class Probe : HttpMessageHandler
    {
        internal bool Fail = true;
        internal readonly ConcurrentBag<string> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri.AbsolutePath);
            if (Fail) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            if (uri.Host == "huggingface.co")
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent("[]") });
            if (uri.Host != "build.protomaps.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var archive = new byte[132];
            "PMTiles\x03"u8.CopyTo(archive);
            archive[8] = 127;
            archive[16] = 5;
            archive[97] = archive[98] = archive[99] = 1;
            new byte[] { 1, 0, 1, 1, 1 }.CopyTo(archive, 127);
            var body = new ByteArrayContent(archive);
            body.Headers.ContentRange = new ContentRangeHeaderValue(0, 131, 132);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = body });
        }
    }
}
