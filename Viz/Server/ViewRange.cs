using System.Globalization;
using Orisumi.Query;

namespace Orisumi.Viz;

// A view date is a wall-clock 06:00 to 06:00. Keep the full grid even when today's data ends early.
internal sealed class ViewRange
{
    internal const int Bins = 288, Before = 108;
    internal DateOnly First { get; }
    internal DateOnly Last { get; }
    internal TimeZoneInfo Zone { get; }
    internal long Now { get; }
    internal QueryRange Range => Extend(0, 0);
    internal IEnumerable<DateOnly> Dates => Enumerable.Range(0, Last.DayNumber - First.DayNumber + 1).Select(First.AddDays);

    internal ViewRange(string? from, string? to, TimeZoneInfo zone, long now)
    {
        First = Date(from);
        Last = Date(to);
        Zone = zone;
        Now = now;
        if (Last < First || Last.DayNumber - First.DayNumber >= 366)
            throw new ArgumentException("日期范围应为 1 到 366 天。");
        if (Dates.Any(d => Start(d) >= Start(d.AddDays(1))))
            throw new ArgumentException("所选时区跳过了该日期。");

        static DateOnly Date(string? value) =>
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                && date.Year is > 1 and < 9999 ? date : throw new ArgumentException("日期需要 YYYY-MM-DD。");
    }

    internal long Start(DateOnly date)
    {
        var local = date.ToDateTime(new TimeOnly(6, 0));
        // JavaScript chooses the earlier instant in a fold and advances by the gap for a skipped time.
        var offset = Zone.IsInvalidTime(local) ? Zone.GetUtcOffset(local.AddDays(-1))
            : Zone.IsAmbiguousTime(local) ? Zone.GetAmbiguousTimeOffsets(local).Max() : Zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUnixTimeMilliseconds();
    }

    internal DateOnly DayAt(long ms)
    {
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(ms), Zone);
        return DateOnly.FromDateTime(local.DateTime.AddHours(-6));
    }

    internal QueryRange Extend(int before, int after) =>
        new(Zone, Start(First.AddDays(-before)), Math.Min(Now, Start(Last.AddDays(1 + after))));
}
