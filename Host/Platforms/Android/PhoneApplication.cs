using System.Text.Json;
using Android.App;
using Android.OS;
using Android.Runtime;
using Android.Util;
using Orisumi.Collectors.Android;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Phone;

[Application(Name = "dev.orisumi.PhoneApplication")]
public sealed partial class PhoneApplication(IntPtr handle, JniHandleOwnership ownership) : Dev.Orisumi.NativeApplication(handle, ownership)
{
    private readonly Lazy<Instance> instance = new(() => Context.PackageName == "dev.orisumi"
        ? Instance.Create(Instance.ProductionRoot(), "prod") : Instance.Create(Instance.DevelopmentRoot(), "dev"));

    protected override bool RequiresMigration()
    {
        try { SegmentContract.RequireCurrent(instance.Value.Store); }
        catch (MigrationRequiredException) { return true; }
        catch (Exception e) { Log.Error("Orisumi", e.ToString()); }
        return false;
    }

    protected override string Capture(long end, bool allowed, string action)
    {
        try
        {
            bool? pause = action switch { "pause" => true, "resume" => false, _ => null };
            PhoneSensors? sensors = null;
            NotificationBatch? notifications = null;
            var paused = AndroidCollector.Capture(instance.Value.Store, end, allowed, pause, Clock(),
                (from, until) => AndroidCollector.Decode(QueryUsage(from, until)!),
                after => FetchTouches(after) is { } lines ? AndroidCollector.DecodeTouches(lines) : null, TouchesUntil,
                stopped => sensors = AndroidCollector.DecodeSensors(ReadSensors(stopped)!),
                stopped => notifications = AndroidCollector.DecodeNotifications(ReadNotifications(stopped)!), PauseTime());
            ConfirmNotifications(notifications!.Events.LastOrDefault()?.Id ?? 0);
            ConfirmLocations(sensors!.Location.Samples.Select(sample => sample.Id).DefaultIfEmpty().Max());
            return paused ? "paused" : "active";
        }
        catch (MigrationRequiredException) { return "migration"; }
        catch (Exception e)
        {
            Log.Error("Orisumi", e.ToString());
            return "error";
        }
    }

    private static DeviceClock Clock() => new(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        SystemClock.ElapsedRealtimeNanos(), Java.Util.TimeZone.Default!.ID!);

    protected override string? QueryDay(long begin, long end)
    {
        try
        {
            return JsonSerializer.Serialize(PhoneDay.Read(instance.Value.Store, begin, end, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), PhoneDayJson.Default.PhoneDay);
        }
        catch (Exception e)
        {
            Log.Error("Orisumi", e.ToString());
            return null;
        }
    }
}
