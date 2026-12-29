using System.Globalization;
using System.Text.Json;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class OverviewJson
{
    public static void Write(JsonOutput output, Store location, QueryRange range, bool inventory)
    {
        if (inventory)
        {
            output.WriteObject(json => Inventory(json, location, range));
            return;
        }
        var report = DayQuery.Read(location, range, overview: true);
        var devices = report.Devices.Where(d => d.HasDesktop || d.HasPhone || d.HasBrowser ||
            d.Sessions.Count > 0 || d.VRChat.HasData || d.Activities.Count > 0 || d.Rows.Count > 0).ToLookup(d => d.Day);
        var accounts = report.Accounts.ToLookup(a => a.Day);
        foreach (var day in devices.Select(g => g.Key).Union(accounts.Select(g => g.Key)).OrderBy(d => d.Date))
        {
            foreach (var device in devices[day].OrderByDescending(d => d.ThisHost).ThenBy(d => d.Key, StringComparer.Ordinal))
                output.WriteObject(json => Daily(json, day, device, report.Missing, []));
            if (accounts.Contains(day))
                output.WriteObject(json => Daily(json, day, null, report.Missing, accounts[day]));
        }
    }

    private static void Inventory(Utf8JsonWriter json, Store location, QueryRange range)
    {
        json.WriteStartArray("devices");
        foreach (var device in InventoryQuery.Read(location))
        {
            json.WriteStartObject();
            json.WriteString("device", device.Key);
            json.WriteString("device_name", device.Name);
            json.WriteBoolean("this_host", device.ThisHost);
            json.WriteStartArray("sources");
            foreach (var source in device.Sources)
            {
                json.WriteStartObject();
                json.WriteString("source", source.Source);
                json.WriteNumber("streams", source.Streams);
                json.WriteNumber("segments", source.Segments);
                json.WriteStartArray("missing");
                foreach (var missing in source.Missing) json.WriteStringValue(missing);
                json.WriteEndArray();
                json.WriteStartArray("kinds");
                foreach (var kind in source.Kinds)
                {
                    json.WriteStartObject();
                    json.WriteString("kind", kind.Kind);
                    json.WriteNumber("rows", kind.Rows);
                    json.WriteStartArray("times");
                    foreach (var (field, bounds) in kind.Times)
                    {
                        json.WriteStartObject();
                        json.WriteString("field", field);
                        json.WriteString("min", range.Format(bounds.Min));
                        json.WriteString("max", range.Format(bounds.Max));
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    private static void Daily(Utf8JsonWriter json, DayRange day, DayDevice? device, string[] missing, IEnumerable<DayAccount> accounts)
    {
        json.WriteString("date", day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        json.WriteString("device", device?.Key);
        json.WriteString("device_name", device?.Name);
        json.WriteString("from", day.Format(day.From));
        json.WriteString("to", day.Format(day.To));
        json.WriteStartArray("missing");
        foreach (var gap in missing) json.WriteStringValue(gap);
        json.WriteEndArray();
        if (device == null)
        {
            DayJson.WriteAccounts(json, accounts, overview: true);
            return;
        }
        if (device.HasDesktop)
        {
            var summary = device.Summary;
            json.WriteStartObject("desktop");
            json.WriteNumber("observed_ms", summary.Observed);
            json.WriteNumber("active_ms", summary.Active);
            json.WriteNumber("active_estimated_ms", summary.Estimated);
            json.WriteNumber("remote_ms", summary.Remote);
            json.WriteNumber("unknown_ms", summary.Unknown);
            var idle = summary.Presence.Where(s => s.State == "idle").ToArray();
            json.WriteNumber("idle_ms", idle.Sum(s => s.End - s.Start));
            json.WriteStartObject("idle_while");
            foreach (var kind in AccompanyingFact.Kinds)
                json.WriteNumber(kind, idle.Where(s => s.While.Any(f => f.Kind == kind)).Sum(s => s.End - s.Start));
            json.WriteEndObject();
            json.WriteNumber("key_presses", device.KeyPresses);
            json.WriteNumber("mouse_presses", device.MousePresses);
            Apps(json, summary.Attention);
            json.WriteEndObject();
        }
        if (device.HasPhone)
        {
            var summary = device.Summary;
            json.WriteStartObject("phone");
            json.WriteNumber("observed_ms", summary.Observed);
            json.WriteNumber("active_ms", summary.Active);
            json.WriteNumber("unknown_ms", summary.Unknown);
            json.WriteNumber("idle_ms", summary.Presence.Where(s => s.State == "idle").Sum(s => s.End - s.Start));
            if (device.Touches is long taps) json.WriteNumber("touches", taps);
            else json.WriteNull("touches");
            Apps(json, summary.Attention);
            json.WriteEndObject();
        }
        if (device.HasBrowser)
        {
            json.WriteStartObject("browser");
            json.WriteNumber("visits", device.VisitCount);
            json.WriteNumber("downloads", device.DownloadCount);
            json.WriteNumber("bookmarks_added", device.BookmarksAdded);
            json.WriteNumber("bookmarks_used", device.BookmarksUsed);
            json.WriteEndObject();
        }
        if (device.Sessions.Count > 0)
        {
            json.WriteStartObject("agents");
            foreach (var group in device.Sessions.GroupBy(s => s.Source))
            {
                json.WriteStartObject(group.Key);
                json.WriteNumber("sessions", group.Count());
                json.WriteNumber("prompts", group.Sum(s => s.Prompts));
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }
        if (device.VRChat is { HasData: true } vrchat)
        {
            json.WriteStartObject("vrchat");
            json.WriteNumber("launches", vrchat.Launches.Count);
            json.WriteNumber("game_ms", vrchat.Launches.Sum(l => l.Span.End - l.Span.Start));
            json.WriteNumber("rooms", vrchat.Rooms.Count);
            json.WriteNumber("room_ms", vrchat.Rooms.Sum(r => r.Span.End - r.Span.Start));
            json.WriteNumber("worlds", vrchat.Rooms.Select(r => r.WorldId).OfType<string>().Distinct().Count());
            json.WriteNumber("players", vrchat.Rooms.SelectMany(r => r.Players).DistinctBy(p => p.Id ?? p.Name).Count());
            json.WriteEndObject();
        }
        DayJson.WriteCounts(json, device);
    }

    private static void Apps(Utf8JsonWriter json, List<AttentionSpan> attention)
    {
        var switches = 0;
        for (var i = 1; i < attention.Count; i++)
            if (attention[i - 1].Value.App.Id != attention[i].Value.App.Id) switches++;
        json.WriteNumber("app_switches", switches);
        json.WriteStartArray("apps");
        foreach (var app in DayDevice.AppTotals(attention).Take(5))
        {
            json.WriteStartObject();
            json.WriteString("app", app.App.Name);
            json.WriteString("app_id", app.App.Id);
            json.WriteNumber("active_ms", app.Active);
            json.WriteNumber("remote_ms", app.Remote);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }
}
