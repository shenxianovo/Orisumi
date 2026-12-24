using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

public abstract record DesktopPress(string Device, long? HeldMs);
public sealed record KeyPress(string Device, long? HeldMs, long Code, long? ScanCode, bool? Extended, long? Mods)
    : DesktopPress(Device, HeldMs);
public sealed record MousePress(string Device, long? HeldMs, long Button, double? X, double? Y, double? UpX, double? UpY)
    : DesktopPress(Device, HeldMs);

public static class InputQuery
{
    public static IEnumerable<Event<DesktopPress>> Read(Store store, QueryRange range, string? device = null) =>
        Presses(store, range, device).OrderBy(p => p.At).ThenBy(p => p.Value.Device, StringComparer.Ordinal)
            .ThenBy(p => p.Stamp!.Ref.ToString(), StringComparer.Ordinal);

    // Counting by time requires only the timestamp and kind, in any order.
    internal static IEnumerable<(long At, bool IsKey)> PressTimes(FactStream stream, QueryRange range)
    {
        foreach (var row in SegmentRows.Read(stream.Paths, """
            SELECT at,1 FROM key_press WHERE at >= $from AND at < $to
            UNION ALL SELECT at,0 FROM mouse_press WHERE at >= $from AND at < $to
            """, range.From, range.To))
            yield return (row.GetInt64(0), row.GetBoolean(1));
    }

    private static IEnumerable<Event<DesktopPress>> Presses(Store store, QueryRange range, string? device)
    {
        if (range.From >= range.To) yield break;
        foreach (var facts in FactDevice.Read(store, ["macos", "windows"]))
        {
            if (device != null && device != facts.Key) continue;
            foreach (var (source, streams) in facts.Sources)
            foreach (var stream in streams)
            foreach (var r in SegmentRows.Read(SegmentFolder.SelectSegments(stream.Paths, range.From, range.To), """
                SELECT at,seq,held_ms,code,scan_code,is_extended,mods,NULL,NULL,NULL,NULL,NULL
                FROM key_press WHERE at >= $from AND at < $to
                UNION ALL
                SELECT at,seq,held_ms,NULL,NULL,NULL,NULL,button,x,y,up_x,up_y
                FROM mouse_press WHERE at >= $from AND at < $to
                """, range.From, range.To))
            {
                var at = r.GetInt64(0);
                var held = r.Number(2);
                double? Coordinate(int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
                DesktopPress value = r.IsDBNull(7)
                    ? new KeyPress(facts.Key, held, r.GetInt64(3), r.Number(4), r.IsDBNull(5) ? null : r.GetBoolean(5), r.Number(6))
                    : new MousePress(facts.Key, held, r.GetInt64(7), Coordinate(8), Coordinate(9), Coordinate(10), Coordinate(11));
                yield return new(at, value, new(at, new(source, stream.Id, r.GetInt64(1))));
            }
        }
    }
}
