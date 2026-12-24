using System.Globalization;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Viz;

internal static class Inventory
{
    internal static object Read(Store store, TimeZoneInfo zone)
    {
        var devices = new List<object>();
        int? first = null;
        foreach (var device in InventoryQuery.Read(store))
        {
            long? start = null, end = null;
            var phone = false;
            foreach (var source in device.Sources)
            {
                phone |= source.Source == "android";
                foreach (var kind in source.Kinds)
                foreach (var (field, bounds) in kind.Times)
                {
                    if (field == "at")
                    {
                        start = Math.Min(start ?? bounds.Min, bounds.Min);
                        end = Math.Max(end ?? bounds.Max, bounds.Max);
                    }
                    // A saved post's publication date can precede the user's history by decades.
                    if (source.Source is "x" or "sync" ||
                        source.Source == "bilibili" && kind.Kind is not ("history_item" or "engagement" or "folder_item")) continue;
                    var year = Local(bounds.Min).Year;
                    if (year >= 2000 && (first == null || year < first)) first = year;
                }
            }
            devices.Add(new { device.Key, device.Name, phone, first = Month(start), last = Month(end) });
        }
        return new { devices, first = first?.ToString(CultureInfo.InvariantCulture) };

        DateTimeOffset Local(long at) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(at), zone);
        string? Month(long? at) => at == null ? null : Local(at.Value).ToString("yyyy-MM", CultureInfo.InvariantCulture);
    }
}
