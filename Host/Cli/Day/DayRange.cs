using Orisumi.Query;

namespace Orisumi.Cli;

internal sealed record DayRange(DateOnly Date, TimeZoneInfo Zone, long From, long To) : QueryRange(Zone, From, To)
{
    internal static DayRange At(QueryRange range, long at)
    {
        var date = range.DateAt(at);
        return new(date, range.Zone, Math.Max(range.From, Midnight(date, range.Zone)),
            Math.Min(range.To, Midnight(date.AddDays(1), range.Zone)));
    }

    internal static DayRange Create(string? date, string? zoneId)
    {
        var zone = ResolveZone(zoneId);
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var start = today;
        if (date != null && !TryDate(date, out start)) throw new ArgumentException("--date 需要 YYYY-MM-DD 格式。");
        var from = Midnight(start, zone);
        var to = start >= today ? now.ToUnixTimeMilliseconds() : Midnight(start.AddDays(1), zone);
        return new(start, zone, from, Math.Max(from, to));
    }
}

internal static class LocalDays
{
    internal static DateOnly DateAt(this QueryRange range, long at) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(at), range.Zone).DateTime);
}
