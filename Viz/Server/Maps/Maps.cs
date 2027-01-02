using System.Text.RegularExpressions;
using IO = System.IO.File;
using Orisumi.Core;

namespace Orisumi.Viz;

internal sealed record MapState(MapSheet[] Sheets, double? Progress, string? Error);
internal sealed record MapSheet(string Key, string Kind, double E, double N, double W, double D, long Version);

internal sealed class Maps(string directory, HttpClient http, CancellationToken stopping)
{
    private readonly Lock gate = new();
    private double? progress;
    private string? error;
    private DateTime retry;

    internal static SheetPlan[] Plan(IReadOnlyList<Spot> spots) => SheetPlan.Layout(spots);

    private string PathOf(string key) => Path.Combine(directory, key);

    internal string? File(string name) => Open(name)?.Path;

    internal (string Path, long Version)? Open(string name)
    {
        if (!Regex.IsMatch(name, @"\A(?:wide|city|street)--?[0-9]+--?[0-9]+(?:-[0-9]+)?\.(?:json|bin)\z")) return null;
        lock (gate) return Cached(Path.GetFileNameWithoutExtension(name)) is { } ready ? (PathOf(name), ready.Version) : null;
    }

    private sealed record Ready(long Version, string Source);
    private Ready? Cached(string key)
    {
        string path = PathOf(key);
        if (!IO.Exists(path + ".ready")) return null;
        var (nx, ny) = SheetPlan.Dimensions(key[..key.IndexOf('-')]);
        var bin = new FileInfo(path + ".bin");
        var json = new FileInfo(path + ".json");
        if (!bin.Exists || bin.Length != 8L * nx * ny || !json.Exists) return null;
        string[] fields = IO.ReadAllText(path + ".ready").Split(' ');
        return fields.Length == 3 && long.TryParse(fields[0], out long version)
            && long.TryParse(fields[1], out long length) && json.Length == length ? new(version, fields[2]) : null;
    }

    private sealed record Group(SheetPlan Area, SheetPlan[] Sheets, string Gba)
    {
        internal bool NeedsGba => Area.Kind == "city" && !IO.Exists(Gba);
        internal string Source => Area.Kind == "city" && new FileInfo(Gba) is { Exists: true, Length: > 0 }
            ? Area.Key : "osm";
    }

    internal MapState Read(IReadOnlyList<Spot> spots)
    {
        var plans = Plan(spots);
        var cities = plans.Where(s => s.Kind == "city").ToArray();
        var streets = plans.Where(s => s.Kind == "street").ToLookup(s =>
            cities.MinBy(c => Math.Max(Math.Abs(c.E - s.E), Math.Abs(c.N - s.N)))!);
        var groups = plans.Where(s => s.Kind != "street")
            .Select(s => new Group(s, [s, .. streets[s]], PathOf(s.Key + ".gba"))).ToArray();
        lock (gate)
        {
            var cached = plans.ToDictionary(s => s, s => Cached(s.Key));
            var sheets = plans.Where(s => cached[s] != null).Select(s =>
                new MapSheet(s.Key, s.Kind, s.E, s.N, s.W, s.D, cached[s]!.Version)).ToArray();
            if (progress == null && DateTime.UtcNow >= retry && !stopping.IsCancellationRequested)
            {
                error = null;
                var missing = groups.Where(g => g.NeedsGba || g.Sheets.Any(s => cached[s]?.Source != g.Source)).ToArray();
                if (missing.Length > 0)
                {
                    progress = 0;
                    _ = Task.Run(() => Prepare(missing, cached));
                }
            }
            return new(sheets, progress, error);
        }
    }

    private async Task Prepare(Group[] groups, Dictionary<SheetPlan, Ready?> cached)
    {
        string stage = "准备地图缓存";
        try
        {
            Directory.CreateDirectory(directory);
            // Another service on this computer may be at it. What it makes is found here the next time.
            using var alone = Claim();
            if (alone == null)
            {
                lock (gate) retry = DateTime.UtcNow.AddMinutes(1);
                return;
            }
            Directory.CreateDirectory(PathOf("v"));
            Directory.CreateDirectory(PathOf("d"));
            var download = new MapDownload(http);
            var vectors = new PmTiles(download);
            var buildings = new Gba(download);
            int total = groups.Length + groups.Count(g => g.NeedsGba), done = 0;
            void Part(double part) { lock (gate) progress = (done + part) / total; }
            void Advance() { done++; Part(0); }

            foreach (var group in groups)
            {
                stopping.ThrowIfCancellationRequested();
                var area = group.Area;
                string source = group.Source;
                var pending = group.Sheets.Where(s => cached[s]?.Source != source).ToArray();
                if (pending.Length > 0)
                {
                    stage = "下载矢量地图";
                    // Only a whole city or a wide sheet may determine network requests.
                    var tiles = area.Tiles(area.Grid.Vector);
                    if (area.Kind == "city") tiles = tiles.Concat(area.Tiles(15));
                    await vectors.Fetch(tiles, directory, stopping);
                    stage = "下载高程";
                    var dem = area.Tiles(area.Grid.Dem);
                    if (area.Kind == "city") dem = dem.Concat(area.Tiles(13));
                    await Parallel.ForEachAsync(dem, MapDownload.Parallelism(stopping), async (tile, token) =>
                    {
                        string path = PathOf($"d/{tile.Name}.png");
                        if (IO.Exists(path)) return;
                        var url = new Uri($"https://s3.amazonaws.com/elevation-tiles-prod/terrarium/{tile.Z}/{tile.X}/{tile.Y}.png");
                        var part = await download.Get(url, token);
                        MapDownload.Save(path, stream => stream.Write(part?.Data ?? []));
                    });
                    stage = "烘焙地图";
                    foreach (var sheet in pending) Bake(sheet, source);
                }
                Advance();
            }
            foreach (var group in groups.Where(g => g.NeedsGba))
            {
                stage = "下载建筑";
                await buildings.Fetch(group.Area, group.Gba, Part, stopping);
                stage = "烘焙建筑";
                if (group.Source != "osm")
                    foreach (var sheet in group.Sheets) Bake(sheet, group.Source);
                Advance();
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception e)
        {
            Console.Error.WriteLine($"{stage}失败：{e.Message}");
            lock (gate)
            {
                error = stage.EndsWith("建筑") ? "房子没下全，十分钟后再试。" : "地图没下全，十分钟后再试。";
                retry = DateTime.UtcNow.AddMinutes(10);
            }
        }
        finally { lock (gate) progress = null; }
    }

    private FileStream? Claim()
    {
        try { return new(PathOf("lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    private void Bake(SheetPlan sheet, string source)
    {
        stopping.ThrowIfCancellationRequested();
        var (nx, ny) = SheetPlan.Dimensions(sheet.Kind);
        string path = PathOf(sheet.Key);
        var bake = new MapBake(sheet, directory, stopping);
        bake.Write(path + ".new", source == "osm" ? null : PathOf(source + ".gba"), nx, ny);
        lock (gate)
        {
            // Publish the pair only after both renames, including after a process restart.
            long version = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), (Cached(sheet.Key)?.Version ?? 0) + 1);
            IO.Delete(path + ".ready");
            AtomicFile.Replace(path + ".new.json", path + ".json");
            AtomicFile.Replace(path + ".new.bin", path + ".bin");
            long length = new FileInfo(path + ".json").Length;
            MapDownload.Save(path + ".ready", stream =>
            {
                using var writer = new StreamWriter(stream);
                writer.Write($"{version} {length} {source}");
            });
        }
    }
}
