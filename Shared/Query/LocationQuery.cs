using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

// Where the phone said it was. Nothing is inferred between two fixes: whether one stayed or travelled is up to the reader.
public static class LocationQuery
{
    // Degrees as the system gave them. The accuracy is the radius that holds the true position two times out of three.
    public sealed record Fix(double Latitude, double Longitude, double? AccuracyM);

    public static IEnumerable<Event<Fix>> Fixes(Store store, QueryRange range)
    {
        foreach (var stream in FactStream.Read(store, "android"))
        foreach (var row in SegmentRows.Read(stream.Paths, """
            SELECT fixed_at,latitude,longitude,accuracy_m,seq,at FROM location
            WHERE is_mock=0 AND fixed_at >= $from AND fixed_at < $to
            """, range.From, range.To))
            yield return new(row.GetInt64(0), new(row.GetDouble(1), row.GetDouble(2), row.IsDBNull(3) ? null : row.GetDouble(3)),
                new(row.GetInt64(5), new("android", stream.Id, row.GetInt64(4))));
    }

    // A row is only written when the network is another one, so it holds until the next row, or until it was no longer looked at.
    public static IEnumerable<Interval<string>> Networks(Store store, QueryRange range)
    {
        foreach (var stream in FactStream.Read(store, "android"))
        {
            var rows = SampleRow.Read(stream.Paths, "wifi", ["ssid"]).Where(r => r.Fields.ContainsKey("ssid")).ToArray();
            if (rows.Length == 0) continue;
            var closed = SegmentFolder.LoadStreamContext(stream.Paths, long.MinValue, long.MaxValue).Channels
                .Where(c => c is { Name: "wifi", Available: 0 }).Select(c => c.At).ToArray();
            var end = stream.Runs().Values.Max(r => r.Confirmed) ?? rows[^1].At;
            for (var i = 0; i < rows.Length; i++)
            {
                if (rows[i].Fields["ssid"] is not string { Length: > 0 } name) continue;
                var at = rows[i].At;
                var until = Math.Max(at, closed.Where(c => c > at).Append(i + 1 < rows.Length ? rows[i + 1].At : end).Min());
                if (at < range.To && until >= range.From) yield return new(at, until, name, new(at, new("android", stream.Id, rows[i].Seq)));
            }
        }
    }
}
