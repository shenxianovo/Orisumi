namespace Orisumi.Viz;

internal sealed record Spot(double Lat, double Lon, long Ms);

internal readonly record struct MapPoint(double E, double N)
{
    internal static readonly double Scale = Math.Cos(30.4 * Math.PI / 180);
    private static readonly double K = 6378137 * Scale;
    internal static readonly double World = 2 * Math.PI * K;

    internal static MapPoint From(double lat, double lon) =>
        new(K * (lon * Math.PI / 180), K * Math.Asinh(Math.Tan(lat * Math.PI / 180)));
    internal double Lon => E / K * 180 / Math.PI;
    internal double Lat => Math.Atan(Math.Sinh(N / K)) * 180 / Math.PI;
}

internal readonly record struct Tile(int Z, int X, int Y)
{
    internal double Size => MapPoint.World / (1 << Z);
    internal MapPoint Point(double x, double y) =>
        new((X + x) * Size - MapPoint.World / 2, MapPoint.World / 2 - (Y + y) * Size);
    internal string Name => $"{Z}-{X}-{Y}";
}

internal sealed record SheetPlan(string Key, string Kind, double E, double N, double W, double D)
{
    internal static (int Nx, int Ny) Dimensions(string kind) => kind switch
    {
        "street" => (512, 512),
        "city" => (640, 640),
        _ => (900, 594)
    };

    internal (int Vector, int Dem) Grid => Kind switch
    {
        "street" => (15, 13),
        "city" => (12, 11),
        _ => (8 - (int)Math.Log2(W / 800000), 9 - (int)Math.Log2(W / 800000))
    };

    internal MapPoint SouthWest => new(E - W / 2, N - D / 2);
    internal MapPoint NorthEast => new(E + W / 2, N + D / 2);
    internal bool Contains(MapPoint p, double margin = 0) =>
        Math.Abs(E - p.E) <= W / 2 - margin && Math.Abs(N - p.N) <= D / 2 - margin;

    internal IEnumerable<Tile> Tiles(int z)
    {
        int Index(double v) => (int)Math.Floor((v / MapPoint.World + 0.5) * (1 << z));
        for (int x = Math.Max(0, Index(SouthWest.E)); x <= Math.Min((1 << z) - 1, Index(NorthEast.E)); x++)
            for (int y = Math.Max(0, Index(-NorthEast.N)); y <= Math.Min((1 << z) - 1, Index(-SouthWest.N)); y++)
                yield return new(z, x, y);
    }

    internal static SheetPlan[] Layout(IReadOnlyList<Spot> spots)
    {
        if (spots.Count == 0) return [];
        // As coarse as the cities: what is fetched for it must not tell more.
        var points = spots.Select(s => Snap(s.Lat, s.Lon, 4)).ToArray();
        var mid = new MapPoint((points.Min(p => p.E) + points.Max(p => p.E)) / 2,
            (points.Min(p => p.N) + points.Max(p => p.N)) / 2);
        var center = Snap(mid.Lat, mid.Lon, 1);
        int width = 800000;
        while (width < 12800000 && points.Any(p => Math.Abs(p.E - center.E) > width * 0.4
            || Math.Abs(p.N - center.N) > width * 0.66 * 0.4)) width *= 2;
        var result = new List<SheetPlan> { new($"{Key("wide", center)}-{width}", "wide",
            center.E, center.N, width, width * 0.66) };
        foreach (var s in spots.Where(s => s.Ms >= 1800000).OrderByDescending(s => s.Ms).ThenBy(s => s.Lat).ThenBy(s => s.Lon))
        {
            var point = MapPoint.From(s.Lat, s.Lon);
            Add("city", 4, 52000, 5000);
            Add("street", 100, 8000, 1000);

            void Add(string kind, int steps, int size, int margin)
            {
                if (result.Any(plan => plan.Kind == kind && plan.Contains(point, margin))) return;
                var c = Snap(s.Lat, s.Lon, steps);
                // At high latitudes a quarter degree can exceed the city margin.
                string key = Key(kind, c);
                if (!result.Any(plan => plan.Key == key)) result.Add(new(key, kind, c.E, c.N, size, size));
            }
        }
        return result.ToArray();

        static string Key(string kind, MapPoint c) =>
            FormattableString.Invariant($"{kind}-{Math.Round(c.Lat * 100)}-{Math.Round(c.Lon * 100)}");
        static MapPoint Snap(double lat, double lon, int steps) =>
            MapPoint.From(Math.Floor(lat * steps + 0.5) / steps, Math.Floor(lon * steps + 0.5) / steps);
    }
}
