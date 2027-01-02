using System.Text.Json;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Viz;

// Where one was, worked out anew from the fixes on every read: places, the stays at them and the ways between.
internal sealed class Places(Store store, string? namesFile)
{
    internal sealed record Name(string Text, double Lat, double Lon);
    // Numbered by the first visit, over everything ever recorded, so that a place keeps its number in every range.
    // `Same` is the one it is counted as, when both were given one name.
    internal sealed record Place(int Id, string Name, bool Given, double Lat, double Lon, long Ms, int Same);
    internal sealed record Stay(int Place, long A, long B);
    internal sealed record Point(long At, double Lat, double Lon);
    internal sealed record All(Place[] Places, Stay[] Stays, Point[][] Ways);

    private const long Minute = 60_000;
    private const long Shortest = 10 * Minute; // at least two fixes, twelve minutes apart as a rule
    private const long Resting = 8 * 60 * Minute; // a sleeping phone is silent for hours
    private const long Silent = 45 * Minute, Unheard = 12 * 60 * Minute; // the longest journey without reception
    private const double Close = 90, Near = 110, Named = 150, SameName = 1000, Travelling = 20; // metres, and kilometres an hour

    private readonly Lock writing = new();
    internal bool Writable => namesFile != null;

    private Name[] Names() => namesFile != null && File.Exists(namesFile)
        ? JsonSerializer.Deserialize<Name[]>(File.ReadAllBytes(namesFile), JsonSerializerOptions.Web)! : [];

    // A name belongs to the nearest place only, or two houses side by side could not be told apart.
    private static int Nearest<T>(IReadOnlyList<T> places, Name name, Func<T, (double Lat, double Lon)> at) =>
        places.Select((p, i) => (i, d: Metres(at(p).Lat, at(p).Lon, name.Lat, name.Lon))).Where(p => p.d < Named)
            .OrderBy(p => p.d).Select(p => p.i).FirstOrDefault(-1);

    // An empty name takes the given one away. What goes by one name is renamed as one.
    internal void Rename(Name name)
    {
        lock (writing)
        {
            var places = Read().Places;
            int Of(Name n) => Nearest(places, n, p => (p.Lat, p.Lon)) is >= 0 and var i ? places[i].Same : -1;
            var place = Of(name);
            if (place < 0) return;
            var names = Names().Where(n => Of(n) != place).ToList();
            if (name.Text.Length > 0) names.AddRange(places.Where(p => p.Same == place).Select(p => name with { Lat = p.Lat, Lon = p.Lon }));
            Directory.CreateDirectory(Path.GetDirectoryName(namesFile!)!);
            File.WriteAllBytes(namesFile + ".new", JsonSerializer.SerializeToUtf8Bytes(names, JsonSerializerOptions.Web));
            AtomicFile.Replace(namesFile + ".new", namesFile!);
        }
    }

    internal All Read()
    {
        var ever = new QueryRange(TimeZoneInfo.Utc, 0, long.MaxValue);
        return Work(LocationQuery.Fixes(store, ever).ToArray(), LocationQuery.Networks(store, ever).ToArray(), Names());
    }

    internal object Read(ViewRange view)
    {
        var (places, stays, ways) = Read();
        var range = view.Range;
        var within = stays.Where(s => s.A < range.To && s.B > range.From).ToArray();
        var seen = within.Select(s => s.Place).ToHashSet();
        return new
        {
            writable = Writable,
            places = places.Where(p => seen.Contains(p.Id)).Select(p => new { p.Id, p.Name, p.Given, p.Lat, p.Lon }),
            stays = within,
            ways = ways.Where(w => w[0].At < range.To && w[^1].At > range.From)
        };
    }

    // A record belongs to the day it begins on, so a night is cut at 06:00.
    internal IEnumerable<object> Lane(ViewRange view)
    {
        var (places, stays, _) = Read();
        return view.Dates.SelectMany(date =>
        {
            var (from, to) = (view.Start(date), view.Start(date.AddDays(1)));
            return stays.Where(s => s.A < to && s.B > from).Select(s =>
            {
                var at = Math.Max(s.A, from);
                return new { id = $"place {at}", at, end = Math.Min(s.B, to), text = places[s.Place].Name };
            });
        });
    }

    internal static All Work(IReadOnlyList<Event<LocationQuery.Fix>> read, IReadOnlyList<Interval<string>> networks, Name[] names)
    {
        var fixes = read.OrderBy(f => f.At).DistinctBy(f => f.At).ToArray();
        var spots = new List<(double Lat, double Lon, long Ms)>();
        var stays = new List<Stay>();
        var loose = new List<Point>(); // on the way
        for (var i = 0; i < fixes.Length;)
        {
            var (last, lat, lon) = Gather(fixes, i);
            var ms = fixes[last].At - fixes[i].At;
            if (ms < Shortest)
            {
                loose.Add(new(fixes[i].At, fixes[i].Value.Latitude, fixes[i].Value.Longitude));
                i++;
                continue;
            }
            var id = spots.Select((s, n) => (n, d: Metres(s.Lat, s.Lon, lat, lon))).Where(s => s.d < Near)
                .OrderBy(s => s.d).Select(s => s.n).FirstOrDefault(-1);
            if (id < 0)
            {
                id = spots.Count;
                spots.Add((lat, lon, ms));
            }
            else
            {
                var s = spots[id];
                var part = (double)ms / (s.Ms + ms);
                spots[id] = (s.Lat + (lat - s.Lat) * part, s.Lon + (lon - s.Lon) * part, s.Ms + ms);
            }
            if (stays.Count > 0 && stays[^1].Place == id && fixes[i].At - stays[^1].B < 2 * Shortest) stays[^1] = stays[^1] with { B = fixes[last].At };
            else stays.Add(new(id, fixes[i].At, fixes[last].At));
            i = last + 1;
        }

        // The same name given to two spots side by side makes one place of them.
        var bound = names.ToLookup(n => Nearest(spots, n, s => (s.Lat, s.Lon)));
        var given = spots.Select((s, i) => bound[i].MinBy(n => Metres(n.Lat, n.Lon, s.Lat, s.Lon))?.Text).ToArray();
        var same = Enumerable.Range(0, spots.Count).ToArray();
        for (var i = 0; i < same.Length; i++)
            if (given[i] != null)
                same[i] = same[Enumerable.Range(0, i + 1).First(j => j == i || given[j] == given[i] &&
                    Metres(spots[i].Lat, spots[i].Lon, spots[j].Lat, spots[j].Lon) < SameName)];
        var merged = new List<Stay>();
        foreach (var stay in stays.Select(s => s with { Place = same[s.Place] }))
            if (merged.Count > 0 && merged[^1].Place == stay.Place && stay.A - merged[^1].B < 2 * Shortest) merged[^1] = merged[^1] with { B = stay.B };
            else merged.Add(stay);

        var sums = merged.ToLookup(s => s.Place, s => s.B - s.A);
        var wifi = Networks(merged, networks);
        var taken = new Dictionary<string, int>();
        var places = spots.Select((s, i) =>
        {
            var name = given[i];
            if (name == null && wifi.TryGetValue(i, out var network))
            {
                // A campus has one network in all its houses.
                var n = taken[network] = taken.GetValueOrDefault(network) + 1;
                name = n == 1 ? network : $"{network} {n}";
            }
            return new Place(i, name ?? $"地点 {i + 1}", given[i] != null, s.Lat, s.Lon, sums[i].Sum(), same[i]);
        }).ToArray();
        return new(places, [.. merged], Ways(merged, places, loose));
    }

    // The fixes from one on that stay around their middle, where a vaguer one is allowed to lie further off. One that is
    // elsewhere between two that are not is a slip of the network, and not a way there and back. After a long silence a vague
    // one tells nothing: one may have left meanwhile.
    private static (int Last, double Lat, double Lon) Gather(Event<LocationQuery.Fix>[] fixes, int first)
    {
        var (last, lat, lon) = (first, fixes[first].Value.Latitude, fixes[first].Value.Longitude);
        var (sum, slips) = (Weight(first), 0);
        for (var i = first + 1; i < fixes.Length && fixes[i].At - fixes[last].At < Resting; i++)
        {
            if (!Here(i))
            {
                if (slips++ > 0 || i + 1 == fixes.Length || !Here(i + 1)) break;
                continue;
            }
            if (fixes[i].At - fixes[last].At > Silent && Off(i) >= Close) continue;
            slips = 0;
            var (fix, weight) = (fixes[i].Value, Weight(i));
            sum += weight;
            lat += (fix.Latitude - lat) * weight / sum;
            lon += (fix.Longitude - lon) * weight / sum;
            last = i;
        }
        return (last, lat, lon);

        double Off(int i) => Metres(lat, lon, fixes[i].Value.Latitude, fixes[i].Value.Longitude);
        bool Here(int i) => Off(i) < Math.Max(Close, 2 * (fixes[i].Value.AccuracyM ?? 0));
        double Weight(int i) => 1 / Math.Pow(Math.Max(10, fixes[i].Value.AccuracyM ?? 100), 2);
    }

    // What the phone was on for the longest at each place.
    private static Dictionary<int, string> Networks(List<Stay> stays, IReadOnlyList<Interval<string>> networks)
    {
        var sums = new Dictionary<(int Place, string Name), long>();
        var first = 0;
        foreach (var n in networks.OrderBy(n => n.Start))
        {
            while (first < stays.Count && stays[first].B < n.Start) first++;
            for (var i = first; i < stays.Count && stays[i].A <= n.End; i++)
            {
                var key = (stays[i].Place, n.Value);
                // Seen once, it still counts.
                sums[key] = sums.GetValueOrDefault(key) + Math.Max(1, Math.Min(n.End, stays[i].B) - Math.Max(n.Start, stays[i].A));
            }
        }
        return sums.GroupBy(s => s.Key.Place).ToDictionary(g => g.Key, g => g.MaxBy(s => s.Value).Key.Name);
    }

    // From one stay to the next over what was noted in between. Long silence breaks a way, unless one got on too fast meanwhile
    // to have been anywhere else, as in a train without reception.
    private static Point[][] Ways(List<Stay> stays, Place[] places, List<Point> loose)
    {
        var ways = new List<List<Point>>();
        var next = 0;
        for (var i = 0; i <= stays.Count; i++)
        {
            if (i > 0) Add(new(stays[i - 1].B, places[stays[i - 1].Place].Lat, places[stays[i - 1].Place].Lon), true);
            for (; next < loose.Count && (i == stays.Count || loose[next].At < stays[i].B); next++)
                if ((i == 0 || loose[next].At > stays[i - 1].B) && (i == stays.Count || loose[next].At < stays[i].A)) Add(loose[next], false);
            if (i < stays.Count) Add(new(stays[i].A, places[stays[i].Place].Lat, places[stays[i].Place].Lon), false);
        }
        return [.. ways.Where(w => w.Count > 1).Select(w => w.ToArray())];

        void Add(Point p, bool anew)
        {
            if (!anew && ways.Count > 0 && ways[^1][^1] is var last && p.At - last.At is var ms &&
                (ms < Silent || ms < Unheard && Metres(last.Lat, last.Lon, p.Lat, p.Lon) / 1000 > Travelling * ms / 3_600_000)) ways[^1].Add(p);
            else ways.Add([p]);
        }
    }

    internal static double Metres(double lat1, double lon1, double lat2, double lon2)
    {
        const double rad = Math.PI / 180;
        var s = Math.Pow(Math.Sin((lat2 - lat1) * rad / 2), 2) +
            Math.Cos(lat1 * rad) * Math.Cos(lat2 * rad) * Math.Pow(Math.Sin((lon2 - lon1) * rad / 2), 2);
        return 12_742_000 * Math.Asin(Math.Min(1, Math.Sqrt(s)));
    }
}
