using System.Globalization;

namespace Orisumi.Cli.Day;

internal sealed record DayRange(DateOnly Date, TimeZoneInfo Zone, long From, long To)
{
    internal static DayRange Create(string? date, string? zoneId)
    {
        return Create(date, date, zoneId, "--date", "--date");
    }

    internal static DayRange Create(string? first, string? last, string? zoneId, string firstOption = "--from", string lastOption = "--to")
    {
        TimeZoneInfo zone;
        try { zone = zoneId is null ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(zoneId); }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new ArgumentException($"无法读取 IANA 时区：{zoneId}", error);
        }
        if (zoneId is not null && !zone.HasIanaId)
            throw new ArgumentException($"--time-zone 需要 IANA 时区：{zoneId}");
        if (!zone.HasIanaId && TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana))
            zone = TimeZoneInfo.FindSystemTimeZoneById(iana);

        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var start = Parse(first, firstOption);
        var end = Parse(last, lastOption);
        if (start > end) throw new ArgumentException("--from 不能晚于 --to。");
        var from = Midnight(start, zone);
        var to = end >= today ? now.ToUnixTimeMilliseconds() : Midnight(end.AddDays(1), zone);
        return new(start, zone, from, Math.Max(from, to));

        DateOnly Parse(string? value, string option) => value is null ? today :
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new ArgumentException($"{option} 需要 YYYY-MM-DD 格式。");
    }

    internal string Format(long milliseconds) =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds), Zone)
            .ToString("yyyy-MM-dd'T'HH:mm:ss.FFFzzz", CultureInfo.InvariantCulture);

    private static long Midnight(DateOnly date, TimeZoneInfo zone)
    {
        var time = date.ToDateTime(TimeOnly.MinValue);
        if (zone.IsInvalidTime(time))
        {
            // A forward transition can skip midnight or the entire date.
            var valid = time.AddMinutes(1);
            while (zone.IsInvalidTime(valid)) valid = valid.AddMinutes(1);
            const long ticksPerMs = TimeSpan.TicksPerMillisecond;
            var low = valid.AddMinutes(-1).Ticks / ticksPerMs;
            var high = valid.Ticks / ticksPerMs;
            while (high - low > 1)
            {
                var mid = (low + high) / 2;
                if (zone.IsInvalidTime(new DateTime(mid * ticksPerMs))) low = mid;
                else high = mid;
            }
            time = new DateTime(high * ticksPerMs);
        }
        var offset = zone.IsAmbiguousTime(time) ? zone.GetAmbiguousTimeOffsets(time).Max() : zone.GetUtcOffset(time);
        return new DateTimeOffset(time, offset).ToUnixTimeMilliseconds();
    }
}
