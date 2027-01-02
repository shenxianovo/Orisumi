using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Orisumi.Viz;

internal sealed class Gba(MapDownload download)
{
    private const string Dataset = "zhu-xlab/GBA.LoD1";
    private readonly Dictionary<string, string> paths = [];

    private async Task Index(CancellationToken stop)
    {
        string[] continents = ["africa", "asiaeast", "asiawest", "europe", "northamerica", "oceania", "southamerica"];
        var folders = from layer in new[] { "Polygon", "LoD1" } from continent in continents select $"{layer}/{continent}";
        var lists = await Task.WhenAll(folders.Select(async folder =>
        {
            var url = new Uri($"https://huggingface.co/api/datasets/{Dataset}/tree/main/{folder}");
            var part = await download.Get(url, stop) ?? throw new IOException("找不到建筑目录。");
            using var doc = JsonDocument.Parse(part.Data);
            return doc.RootElement.EnumerateArray().Select(file => file.GetProperty("path").GetString()!).ToArray();
        }));
        foreach (var path in lists.SelectMany(list => list)) paths[Path.GetFileName(path)] = path;
    }

    internal static (int X, int Y) Cell(MapPoint p) =>
        ((int)Math.Floor(p.Lon / 5) * 5, (int)Math.Floor(p.Lat / 5) * 5);

    internal static IEnumerable<(int X, int Y)> Cells(SheetPlan city)
    {
        var start = Cell(city.SouthWest);
        for (int x = start.X; x < city.NorthEast.Lon; x += 5)
            for (int y = start.Y; y < city.NorthEast.Lat; y += 5)
                yield return (x, y);
    }

    private static string Name(int x, int y)
    {
        static string Lon(int n) => (n < 0 ? "w" : "e") + Math.Abs(n).ToString("D3");
        static string Lat(int n) => (n < 0 ? "s" : "n") + Math.Abs(n).ToString("D2");
        return $"{Lon(x)}_{Lat(y + 5)}_{Lon(x + 5)}_{Lat(y)}";
    }

    private sealed class Building(MapPoint[] ring)
    {
        internal MapPoint[] Ring => ring;
        internal float Height = float.NaN;
    }

    internal async Task Fetch(SheetPlan city, string file, Action<double> progress, CancellationToken stop)
    {
        if (paths.Count == 0) await Index(stop);
        var buildings = new ConcurrentDictionary<string, Building>();
        var cells = Cells(city).ToArray();
        for (int i = 0; i < cells.Length; i++)
        {
            var (x, y) = cells[i];
            void Report(double part) => progress((i + part / 2) / cells.Length);
            var cell = Name(x, y);
            if (!paths.TryGetValue(cell + ".geojson", out var polygons)) continue;
            int before = buildings.Count;
            await Scan(polygons, 2000000, 4096, data => Near(city, data),
                data => ReadPolygons(city, data, buildings), Report, stop);
            if (buildings.Count > before && paths.TryGetValue(cell + ".json", out var heights))
                await Scan(heights, 320000, 300, data => Heights(data, buildings, true),
                    data => Heights(data, buildings, false), part => Report(1 + part), stop);
        }

        MapDownload.Save(file, stream =>
        {
            using var writer = new BinaryWriter(stream);
            foreach (var b in buildings.Values)
            {
                stop.ThrowIfCancellationRequested();
                writer.Write(b.Height);
                writer.Write(b.Ring.Length);
                foreach (var p in b.Ring)
                {
                    writer.Write(p.E);
                    writer.Write(p.N);
                }
            }
        });
    }

    internal static IEnumerable<(float Height, MapPoint[] Ring)> Read(string file)
    {
        using var stream = File.OpenRead(file);
        using var reader = new BinaryReader(stream);
        while (stream.Position < stream.Length)
        {
            float h = reader.ReadSingle();
            var ring = new MapPoint[reader.ReadInt32()];
            for (int i = 0; i < ring.Length; i++) ring[i] = new(reader.ReadDouble(), reader.ReadDouble());
            yield return (h, ring);
        }
    }

    // Nearby features tend to be contiguous. Sample boundaries and read both adjoining
    // segments on a hit. A short overlap recovers records split by a segment boundary.
    private async Task Scan(string path, int stride, int overlap, Func<byte[], bool> match,
        Action<byte[]> read, Action<double> progress, CancellationToken stop)
    {
        var url = new Uri($"https://huggingface.co/datasets/{Dataset}/resolve/main/{path}");
        var first = await download.Get(url, stop, 0, 2048) ?? throw new IOException("找不到建筑数据。");
        int count = (int)((first.Size + stride - 1) / stride);
        var hits = new bool[count];
        int sampled = 0;

        async Task<byte[]> Part(int index, int length, CancellationToken token) =>
            (await download.Get(first.Url, token, (long)index * stride, length)
                ?? throw new IOException("找不到建筑分段。")).Data;

        await Parallel.ForAsync(0, count, MapDownload.Parallelism(stop), async (i, token) =>
        {
            bool hit = count == 1 || match(i == 0 ? first.Data : await Part(i, 2048, token));
            progress((double)Interlocked.Increment(ref sampled) / count);
            if (!hit) return;
            hits[i] = true;
            if (i > 0) hits[i - 1] = true;
        });
        await Parallel.ForEachAsync(Enumerable.Range(0, count).Where(i => hits[i]),
            MapDownload.Parallelism(stop, 6), async (i, token) => read(await Part(i, stride + overlap, token)));
    }

    private static bool Near(SheetPlan city, ReadOnlySpan<byte> sample)
    {
        int at = sample.IndexOf("[ [ [ "u8);
        if (at < 0 || !Utf8Parser.TryParse(sample[(at + 6)..], out double x, out int length)) return false;
        int next = at + 6 + length + 2;
        return next < sample.Length && Utf8Parser.TryParse(sample[next..], out double y, out _) &&
            city.Contains(new(x * MapPoint.Scale, y * MapPoint.Scale), -2400);
    }

    private static void ReadPolygons(SheetPlan city, ReadOnlyMemory<byte> data, ConcurrentDictionary<string, Building> buildings)
    {
        foreach (var line in data.Span.Split((byte)'\n'))
        {
            var bytes = data[line].TrimEnd(",\r "u8);
            if (!bytes.Span.StartsWith("{ \"type\": \"Feature\""u8) || !bytes.Span.EndsWith("} }"u8)) continue;
            using var doc = JsonDocument.Parse(bytes);
            var feature = doc.RootElement;
            var geometry = feature.GetProperty("geometry");
            var ring = geometry.GetProperty("coordinates")[0];
            if (geometry.GetProperty("type").ValueEquals("MultiPolygon")) ring = ring[0];
            if (!city.Contains(Point(ring[0]))) continue;
            var properties = feature.GetProperty("properties");
            var id = $"{properties.GetProperty("source")}{properties.GetProperty("id")}{properties.GetProperty("region")}";
            var points = new MapPoint[ring.GetArrayLength() - 1];
            int i = 0;
            foreach (var p in ring.EnumerateArray())
                if (i < points.Length) points[i++] = Point(p);
            buildings.TryAdd(id, new(points));
        }

        static MapPoint Point(JsonElement p) => new(p[0].GetDouble() * MapPoint.Scale, p[1].GetDouble() * MapPoint.Scale);
    }

    private static bool Heights(ReadOnlySpan<byte> data, ConcurrentDictionary<string, Building> buildings, bool sample)
    {
        ReadOnlySpan<byte> marker = "\": {\"height\": "u8;
        while (data.IndexOf(marker) is int end && end >= 0)
        {
            int start = data[..end].LastIndexOf((byte)'"');
            var number = data[(end + marker.Length)..];
            if (start >= 0 && buildings.TryGetValue(Encoding.UTF8.GetString(data[(start + 1)..end]), out var b))
            {
                if (sample) return true;
                if (Utf8Parser.TryParse(number, out float h, out int len) && len < number.Length)
                    b.Height = MathF.Round(h, 1);
            }
            data = number;
        }
        return false;
    }
}
