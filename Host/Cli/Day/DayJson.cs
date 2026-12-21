using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Orisumi.Cli.Day;

internal static class DayJson
{
    internal static void Write(TextWriter output, DayRange day, IEnumerable<DayDevice> devices)
    {
        using var bytes = new MemoryStream();
        using var json = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteString("date", day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        json.WriteString("time_zone", day.Zone.Id);
        Time("from", day.From);
        Time("to", day.To);
        json.WriteStartArray("devices");
        foreach (var device in devices)
        {
            var summary = device.Summary;
            var attention = summary.Attention;
            json.WriteStartObject();
            json.WriteString("device", device.Key);
            json.WriteString("device_name", device.Name);
            json.WriteBoolean("this_host", device.ThisHost);
            Strings("time_zones", device.Desktop.TimeZones);
            Array("databases", device.Databases, database =>
            {
                json.WriteString("source", database.Source);
                json.WriteString("database", database.Stream.Id);
                Strings("missing", database.Stream.Missing);
            });
            json.WriteStartObject("summary");
            json.WriteNumber("observed_ms", summary.Observed);
            json.WriteNumber("active_ms", summary.Active);
            json.WriteNumber("active_estimated_ms", summary.Estimated);
            json.WriteNumber("remote_ms", summary.Remote);
            json.WriteNumber("unknown_ms", summary.Unknown);
            Array("apps", DayDevice.AppTotals(attention), app =>
            {
                App(app.App);
                json.WriteNumber("foreground_ms", app.Foreground);
                json.WriteNumber("active_ms", app.Active);
            });
            Array("titles", DayDevice.TitleTotals(attention, 60_000), title =>
            {
                App(title.App);
                json.WriteString("title", title.Title);
                json.WriteNumber("foreground_ms", title.Foreground);
                json.WriteNumber("active_ms", title.Active);
            });
            json.WriteEndObject();
            Array("presence", summary.Presence, span =>
            {
                Time("start", span.Start);
                Time("end", span.End);
                foreach (var (field, value) in span.Data())
                {
                    json.WritePropertyName(field);
                    value!.WriteTo(json);
                }
            });
            Array("attention", attention, span =>
            {
                Time("start", span.Start);
                Time("end", span.End);
                json.WriteNumber("active_ms", span.Active);
                json.WriteString("ref", span.Stamp?.Ref.ToString());
                if (span.RemoteData() is { } remote)
                {
                    json.WritePropertyName("remote");
                    remote.WriteTo(json);
                }
                App(span.Value.App);
                json.WriteString("title", span.Value.Title);
                if (device.Desktop.IsBrowser(span.Value.App))
                {
                    if (span.Value.Tab is not { } tab) json.WriteNull("tab");
                    else
                    {
                        json.WriteStartObject("tab");
                        json.WriteString("url", tab.Url);
                        json.WriteString("title", tab.Title);
                        json.WriteEndObject();
                    }
                }
                if (device.Desktop.AgentData(span.Value) is { } agent)
                {
                    json.WritePropertyName("agent");
                    agent.WriteTo(json);
                }
            });
            Array("agent_sessions", device.Sessions.OrderBy(session => session.Start), session =>
            {
                json.WriteString("source", session.Source);
                json.WriteString("id", session.Id);
                json.WriteString("title", session.Title);
                json.WriteString("cwd", session.Cwd);
                json.WriteString("git_branch", session.Branch);
                Time("start", session.Start);
                Time("end", session.End);
                json.WriteString("first_ref", session.First.ToString());
                json.WriteString("last_ref", session.Last.ToString());
                json.WriteNumber("prompts", session.Prompts);
                json.WriteNumber("subagents", session.Subagents);
            });
            Array("visits", device.Visits.OrderBy(visit => visit.At), visit =>
            {
                Time("at", visit.At);
                json.WriteString("ref", visit.Ref.ToString());
                json.WriteString("browser", visit.Browser);
                json.WriteString("profile_id", visit.Profile);
                json.WriteString("url", visit.Url);
                json.WriteString("title", visit.Title);
                if (visit.TitleObservedAt is long observed) Time("title_observed_at", observed);
                json.WriteString("transition", visit.Transition);
            });
            Array("downloads", device.Downloads.OrderBy(download => download.Start), download =>
            {
                Time("start", download.Start);
                json.WriteString("ref", download.Ref.ToString());
                json.WriteString("url", download.Url);
                json.WriteString("path", download.Path);
                json.WriteString("state", download.State);
            });
            if (device.VRChat is { HasData: true } vrchat)
            {
                json.WriteStartObject("vrchat");
                Array("launches", vrchat.Launches, launch =>
                {
                    Interval(launch.Span);
                    if (launch.Estimated) json.WriteBoolean("estimated", true);
                    json.WriteString("mode", launch.Mode);
                    json.WriteString("user_name", launch.UserName);
                    json.WriteString("build", launch.Build);
                });
                Array("rooms", vrchat.Rooms, room =>
                {
                    Interval(room.Span);
                    json.WriteString("world_id", room.WorldId);
                    json.WriteString("world_name", room.WorldName);
                    json.WriteString("instance", room.Instance);
                    Array("players", room.Players, player =>
                    {
                        json.WriteString("player_id", player.Id);
                        json.WriteString("player_name", player.Name);
                        json.WriteNumber("together_ms", player.TogetherMs);
                        json.WriteString("ref", player.Ref.ToString());
                    });
                });
                json.WriteStartObject("events");
                foreach (var (kind, count) in vrchat.Events) json.WriteNumber(kind, count);
                json.WriteEndObject();
                json.WriteEndObject();
            }
            WriteRows(json, device);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
        json.Flush();
        output.WriteLine(Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length));

        void Time(string field, long milliseconds) => json.WriteString(field, day.Format(milliseconds));

        void Interval(VRChatSpan span)
        {
            Time("start", span.Start);
            Time("end", span.End);
            json.WriteString("ref", span.Ref.ToString());
            json.WriteString("end_ref", span.EndRef?.ToString());
            json.WriteBoolean("end_estimated", span.EndEstimated);
        }

        void App(DayApp app)
        {
            json.WriteString("app", app.Name);
            json.WriteString("app_id", app.Id);
        }

        void Strings(string field, IEnumerable<string> values)
        {
            json.WriteStartArray(field);
            foreach (var value in values) json.WriteStringValue(value);
            json.WriteEndArray();
        }

        void Array<T>(string field, IEnumerable<T> items, Action<T> write)
        {
            json.WriteStartArray(field);
            foreach (var item in items)
            {
                json.WriteStartObject();
                write(item);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
    }

    internal static void WriteRows(Utf8JsonWriter json, DayDevice device)
    {
        if (device.Rows.Count == 0) return;
        json.WriteStartObject("rows");
        foreach (var (source, counts) in device.Rows)
        {
            json.WriteStartObject(source);
            foreach (var (field, count) in counts) json.WriteNumber(field, count);
            json.WriteEndObject();
        }
        json.WriteEndObject();
    }
}
