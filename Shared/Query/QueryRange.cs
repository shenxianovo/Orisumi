using System.Globalization;
using Orisumi.Core;

namespace Orisumi.Query;

public record QueryRange(TimeZoneInfo Zone, long From, long To)
{
    public static QueryRange Parse(string? first, string? last, string? zoneId, bool defaultToToday = true)
    {
        var zone = ResolveZone(zoneId);
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var (from, to) = Bounds(first, last, zone, defaultToToday ? today : null);
        return new(zone, from ?? long.MinValue, to.HasValue ? Math.Min(to.Value, now.ToUnixTimeMilliseconds()) : long.MaxValue);
    }

    internal static (long? From, long? To) Bounds(string? first, string? last, TimeZoneInfo zone, DateOnly? today = null, string? field = null)
    {
        var (from, firstDay) = Bound(first, false);
        var (to, lastDay) = Bound(last, true);
        // Compare the instants as written; rounding first can reorder two bounds within the same millisecond.
        if (from > to || field != null && firstDay > lastDay)
            throw new ArgumentException(field == null ? "--from 不能晚于 --to。" : $"--where {field}:A..B 的 A 不能晚于 B。");
        return (from.HasValue ? Milliseconds(from.Value) : null, to.HasValue ? Milliseconds(to.Value) : null);

        // UTC ticks since the Unix epoch.
        (long? Ticks, DateOnly? Day) Bound(string? value, bool upper)
        {
            if (value == null && today == null) return default;
            var date = today.GetValueOrDefault();
            if (value != null && !TryDate(value, out date))
            {
                if (Timestamp.TryParse(value, out var time)) return (time.UtcTicks - DateTimeOffset.UnixEpoch.Ticks, null);
                var option = field != null ? $"--where {field}:A..B" : upper ? "--to" : "--from";
                throw new ArgumentException($"{option} 需要 YYYY-MM-DD 或带 Z 或 UTC 偏移的 ISO 8601 时间。");
            }
            if (upper && date == DateOnly.MaxValue) return (long.MaxValue, date);
            return (Midnight(upper ? date.AddDays(1) : date, zone) * TimeSpan.TicksPerMillisecond, date);
        }

        // Facts have millisecond resolution, so both half-open bounds round up.
        static long Milliseconds(long ticks) => ticks == long.MaxValue ? long.MaxValue :
            ticks / TimeSpan.TicksPerMillisecond + (ticks % TimeSpan.TicksPerMillisecond > 0 ? 1 : 0);
    }

    internal bool Contains(long at) => From <= at && at < To;

    internal Day.DayRange DayAt(long at)
    {
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(at), Zone).DateTime);
        return new(date, Zone, Math.Max(From, Midnight(date, Zone)), Math.Min(To, Midnight(date.AddDays(1), Zone)));
    }

    protected static bool TryDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    protected static TimeZoneInfo ResolveZone(string? zoneId)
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

        return zone;
    }

    public string Format(long milliseconds) =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds), Zone)
            .ToString("yyyy-MM-dd'T'HH:mm:ss.FFFzzz", CultureInfo.InvariantCulture);

    protected static long Midnight(DateOnly date, TimeZoneInfo zone)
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
