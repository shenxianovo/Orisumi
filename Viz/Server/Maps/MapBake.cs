using System.Text.Json;

namespace Orisumi.Viz;

internal sealed class MapBake(SheetPlan sheet, string directory, CancellationToken stop)
{
    private readonly List<int[][]> water = [];
    private readonly List<object[]> roads = [];
    private readonly List<int[]> build = [];
    private readonly Dictionary<string, object[]> names = [];
    private readonly double fine = sheet.Kind switch { "street" => 1.5, "city" => 12, _ => 150 * sheet.W / 800000 };

    internal void Write(string output, string? gba, int nx, int ny)
    {
        var terrain = Terrarium.Terrain(sheet, nx, ny, directory, stop);
        var relief = new float[terrain.Length];
        Visit(sheet.Grid.Vector, false, Draw);
        if (sheet.Kind != "wide")
            foreach (var b in Buildings(gba)) Add(b.Height ?? Guess(b.Ring), b.Ring);
        stop.ThrowIfCancellationRequested();
        MapDownload.Save(output + ".json", stream => JsonSerializer.Serialize(stream, new
        {
            e = Round(sheet.E), n = Round(sheet.N), w = sheet.W, d = sheet.D, nx, ny, water, roads, build, names = names.Values
        }));
        MapDownload.Save(output + ".bin", stream =>
        {
            using var writer = new BinaryWriter(stream);
            foreach (float h in terrain) writer.Write(h);
            foreach (float r in relief) writer.Write(r);
        });

        void Add(double height, MapPoint[] ring)
        {
            if (ring.Length < 3) return;
            var m = new MapPoint((ring.Min(p => p.E) + ring.Max(p => p.E)) / 2,
                (ring.Min(p => p.N) + ring.Max(p => p.N)) / 2);
            if (sheet.Kind == "city")
            {
                if (!sheet.Contains(m, 100)) return;
                int i = Round(((m.E - sheet.E) / sheet.W + 0.5) * (nx - 1));
                int j = Round((0.5 - (m.N - sheet.N) / sheet.D) * (ny - 1));
                double cell = sheet.W * sheet.D / (nx * ny);
                relief[j * nx + i] += (float)(height * Math.Min(Area(ring), cell) / cell * 2.2);
            }
            else if (sheet.Contains(m, 60))
            {
                var plain = Simplify(ring);
                var box = new int[1 + 2 * plain.Count];
                box[0] = Round(height * 10);
                for (int i = 0; i < plain.Count; i++)
                {
                    box[2 * i + 1] = Round((plain[i].E - sheet.E) * 10);
                    box[2 * i + 2] = Round((plain[i].N - sheet.N) * 10);
                }
                build.Add(box);
            }
        }
    }

    private void Visit(int z, bool buildings, Action<Tile, Mvt.Feature> visit)
    {
        foreach (var tile in sheet.Tiles(z))
        {
            stop.ThrowIfCancellationRequested();
            string path = Path.Combine(directory, "v", tile.Name);
            if (File.Exists(path)) MapDownload.Use(path, bytes =>
            {
                Mvt.Read(bytes, buildings, f => visit(tile, f));
                return true;
            });
        }
    }

    private static int Round(double n) => (int)Math.Floor(n + 0.5);

    private void Draw(Tile tile, Mvt.Feature f)
    {
        if (f.Layer == "places")
        {
            if (sheet.Kind == "street" || f.Kind != "locality" || f.Paths.Count == 0 ||
                !(f.Detail == "city" || sheet.Kind == "city" && f.Detail == "town")) return;
            var name = f.Chinese ?? f.Name;
            var (x, y) = f.Paths[0][0];
            var p = tile.Point((double)x / f.Extent, (double)y / f.Extent);
            if (!string.IsNullOrEmpty(name) && sheet.Contains(p))
                names.TryAdd(name, [name, Round(p.E - sheet.E), Round(p.N - sheet.N), f.Rank]);
            return;
        }
        if (f.Layer == "water" && f.Type == 3)
        {
            water.Add(f.Paths.Select(Pack).Where(r => r.Length >= 6).ToArray());
            return;
        }
        if (f.Type != 2) return;
        int grade = f.Layer == "water" ? 6 : f.Kind switch
        {
            "highway" => 4, "major_road" => 3, "minor_road" => 1, "rail" => 5, "path" => 0, "aeroway" => 2, _ => -1
        };
        if (grade < 0) return;
        foreach (var path in f.Paths)
            if (Pack(path) is { Length: >= 4 } packed) roads.Add([grade, packed]);

        int[] Pack(List<(int X, int Y)> path)
        {
            var result = new List<int>();
            foreach (var (x, y) in path)
            {
                var p = tile.Point((double)x / f.Extent, (double)y / f.Extent);
                int e = Round(p.E - sheet.E), n = Round(p.N - sheet.N);
                if (result.Count > 0 && double.Hypot(e - result[^2], n - result[^1]) <= fine) continue;
                result.Add(e);
                result.Add(n);
            }
            return result.ToArray();
        }
    }

    internal sealed class Building(MapPoint[] ring, double? height)
    {
        internal readonly MapPoint[] Ring = ring;
        internal double? Height = height;
        internal readonly MapPoint Low = new(ring.Min(p => p.E), ring.Min(p => p.N)), High = new(ring.Max(p => p.E), ring.Max(p => p.N));
        // In the widest part of it half way up, for the middle of an L is not in the house.
        internal MapPoint Middle
        {
            get
            {
                var n = (Low.N + High.N) / 2;
                var cuts = new List<double>();
                for (int i = 0, j = Ring.Length - 1; i < Ring.Length; j = i++)
                    if (Ring[i].N > n != Ring[j].N > n)
                        cuts.Add((Ring[j].E - Ring[i].E) * (n - Ring[i].N) / (Ring[j].N - Ring[i].N) + Ring[i].E);
                cuts.Sort();
                var (a, b) = cuts.Chunk(2).Where(c => c.Length == 2).Select(c => (c[0], c[1])).DefaultIfEmpty((Low.E, High.E)).MaxBy(c => c.Item2 - c.Item1);
                return new((a + b) / 2, n);
            }
        }

        internal bool Holds(MapPoint p)
        {
            bool inside = false;
            for (int i = 0, j = Ring.Length - 1; i < Ring.Length; j = i++)
                if (Ring[i].N > p.N != Ring[j].N > p.N &&
                    p.E < (Ring[j].E - Ring[i].E) * (p.N - Ring[i].N) / (Ring[j].N - Ring[i].N) + Ring[i].E) inside = !inside;
            return inside;
        }

        internal IEnumerable<(int, int)> Cells()
        {
            for (int x = (int)Math.Floor(Low.E / 60); x <= (int)Math.Floor(High.E / 60); x++)
                for (int y = (int)Math.Floor(Low.N / 60); y <= (int)Math.Floor(High.N / 60); y++) yield return (x, y);
        }
    }

    // Each source is full where the other has gaps: OpenStreetMap on a campus, GBA in the town around it.
    // What both have keeps the drawn outline and takes the measured height.
    private List<Building> Buildings(string? gba)
    {
        var all = new List<Building>();
        Visit(15, true, (tile, f) => { if (Osm(tile, f) is { } b) all.Add(b); });
        if (gba == null) return all;
        var drawn = new Dictionary<(int, int), List<Building>>();
        foreach (var b in all)
            foreach (var cell in b.Cells())
                if (drawn.TryGetValue(cell, out var list)) list.Add(b); else drawn[cell] = [b];
        foreach (var (height, ring) in Gba.Read(gba))
        {
            stop.ThrowIfCancellationRequested();
            if (ring.Length < 3 || !sheet.Contains(ring[0])) continue;
            var b = new Building(ring, float.IsNaN(height) ? null : height);
            bool known = false;
            foreach (var other in b.Cells().SelectMany(c => drawn.GetValueOrDefault(c) ?? []))
                if (other.Holds(b.Middle) || b.Holds(other.Middle)) { known = true; other.Height ??= b.Height; }
            if (!known) all.Add(b);
        }
        return all;
    }

    private static double Guess(MapPoint[] ring)
    {
        double area = Area(ring), seed = Math.Abs(Math.Sin(ring[0].E * 12.9 + ring[0].N * 78.2) * 43758.5) % 1;
        return area < 120 ? 4 + seed * 4 : area < 900 ? 12 + seed * 10 : 10 + seed * 8;
    }

    private static Building? Osm(Tile tile, Mvt.Feature f)
    {
        if (f.Kind == "address" || f.Type != 3 || f.Paths.Count == 0) return null;
        var path = f.Paths[0];
        // MVT contains buffered copies in adjacent tiles. Only the midpoint's tile owns a building.
        double x = (path.Min(p => p.X) + path.Max(p => p.X)) / 2.0;
        double y = (path.Min(p => p.Y) + path.Max(p => p.Y)) / 2.0;
        if (x < 0 || y < 0 || x >= f.Extent || y >= f.Extent || path.Count < 4) return null;
        var ring = new MapPoint[path.Count - 1];
        for (int i = 0; i < ring.Length; i++)
            ring[i] = tile.Point((double)path[i].X / f.Extent, (double)path[i].Y / f.Extent);
        return Area(ring) < 12 ? null : new(ring, f.Height);
    }

    private static double Area(MapPoint[] ring)
    {
        double sum = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            var p = ring[i];
            var q = ring[(i + 1) % ring.Length];
            sum += p.E * q.N - q.E * p.N;
        }
        return Math.Abs(sum) / 2;
    }

    private static List<MapPoint> Simplify(MapPoint[] ring)
    {
        var result = ring.ToList();
        while (result.Count > 4)
        {
            int at = -1;
            double best = 1.2;
            for (int i = 0; i < result.Count; i++)
            {
                var p = result[i];
                var a = result[(i + result.Count - 1) % result.Count];
                var b = result[(i + 1) % result.Count];
                double x = b.E - a.E, y = b.N - a.N;
                double length = double.Hypot(x, y);
                double d = length == 0 ? 0 : Math.Abs(x * (a.N - p.N) - y * (a.E - p.E)) / length;
                if (d < best) (at, best) = (i, d);
            }
            if (at < 0) break;
            result.RemoveAt(at);
        }
        return result;
    }
}
