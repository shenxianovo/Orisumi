using System.Text;
using System.Text.Json;
using Orisumi.Capture.Segments;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli.Capture;

internal static class CaptureCoverage
{
    internal static void Write(string store, string first, string last, string? zone, IEnumerable<string> installed,
        TextWriter output, bool thisHost)
    {
        var range = QueryRange.Parse(first, last, zone);
        Write(store, Bound(first, range.From), Bound(last, range.To), installed, output, thisHost);

        // Keep the exact offset and sub-millisecond precision of explicit instants, including future bounds.
        DateTimeOffset Bound(string value, long milliseconds) => Timestamp.TryParse(value, out var instant)
            ? instant : TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds), range.Zone);
    }

    internal static void Write(string store, DateTimeOffset from, DateTimeOffset to, IEnumerable<string> installed, TextWriter output, bool thisHost = false)
    {
        if (from >= to) throw new ArgumentException("--from 必须早于 --to。");
        using var bytes = new MemoryStream();
        using var json = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteString("from", from);
        json.WriteString("to", to);
        json.WriteStartArray("sources");
        var location = new Store(store);
        var host = HostIdentity.Read();
        var devices = DeviceRules.Read(location);
        foreach (var source in location.FactSources().Union(installed).Order(StringComparer.Ordinal))
        {
            var matched = false;
            foreach (var stream in FactStream.Read(location, source)) matched |= WriteSource(source, stream);
            if (!matched) WriteSource(source, null);
        }
        json.WriteEndArray();
        json.WriteEndObject();
        json.Flush();
        output.WriteLine(Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length));

        bool WriteSource(string source, FactStream? stream)
        {
            var streamHost = stream?.Host;
            if (thisHost && streamHost?.IsThisHost(host) == false) return false;
            var hostKey = stream?.Host.DeviceKey(stream.Id);
            json.WriteStartObject();
            json.WriteString("source", source);
            json.WriteString("stream", stream?.Id);
            json.WriteString("status", stream is null ? "no_stream" : "queried");
            json.WriteString("device", hostKey is null ? null : devices.For(hostKey)?.Id ?? hostKey);
            json.WriteString("platform", streamHost?.Platform);
            json.WriteBoolean("this_host", streamHost?.IsThisHost(host) ?? true);
            json.WriteStartArray("evidence");
            if (stream != null) Query(json, source, stream, CeilingMilliseconds(from), CeilingMilliseconds(to));
            json.WriteEndArray();
            json.WriteEndObject();
            return true;
        }
    }

    internal sealed record Evidence(long Run, string Scope, string Mode, long Start, long? Stop, string Kind, string? Detail);

    /// What a stream says about [from, to), oldest first: its runs, its channels' states and its reads.
    internal static (IReadOnlyDictionary<long, FactStream.Run> Runs, List<Evidence> Rows) Read(string source, FactStream stream, long from, long to)
    {
        // Runs last: one that starts in between is known by the time its channels need it.
        var ctx = SegmentFolder.LoadStreamContext(stream.Paths, from, to);
        var runs = stream.Runs();
        var rows = new List<Evidence>();
        foreach (var run in runs.Values)
            Add(new(run.Id, source, "run", run.Start, run.Stop is long stop ? Math.Max(run.Start, stop) : null, run.Reason ?? "unconfirmed", run.Error));
        foreach (var group in ctx.Channels.GroupBy(c => (c.Run, c.Name)))
        {
            var ordered = group.OrderBy(c => c.Seq).ToArray();
            var runStop = runs[group.Key.Run].Stop;
            string? currentMode = null;
            var availRows = new List<(StreamChannel Row, string Mode)>();
            var modeRows = new List<StreamChannel>();
            foreach (var c in ordered)
            {
                if (c.Mode != null) currentMode = c.Mode;
                if (c.Available.HasValue) availRows.Add((c, c.Mode ?? currentMode ?? "channel"));
                else if (c.Mode != null) modeRows.Add(c);
            }
            for (var i = 0; i < availRows.Count; i++)
            {
                var (c, mode) = availRows[i];
                var nextAt = i + 1 < availRows.Count ? availRows[i + 1].Row.At : runStop;
                var end = nextAt.HasValue ? Math.Max(c.At, nextAt.Value) : (long?)null;
                Add(new(c.Run, c.Name, mode, c.At, end, c.Available == 1 ? "available" : "unavailable", c.Reason));
            }
            for (var i = 0; i < modeRows.Count; i++)
            {
                var c = modeRows[i];
                var nextAt = i + 1 < modeRows.Count ? modeRows[i + 1].At : runStop;
                var end = nextAt.HasValue ? Math.Max(c.At, nextAt.Value) : (long?)null;
                Add(new(c.Run, c.Name, c.Mode!, c.At, end, "method_selected", c.Reason));
            }
        }
        foreach (var c in ctx.Coverage)
            Add(new(c.Run, c.Scope, c.Mode, c.Start, c.End is long end ? Math.Max(c.Start, end) : null, c.Evidence, c.Detail));
        return (runs, [.. rows.OrderBy(r => r.Start).ThenBy(r => r.Scope, StringComparer.Ordinal).ThenBy(r => r.Kind, StringComparer.Ordinal)]);

        void Add(Evidence row)
        {
            if (row.Start < to && (row.Stop == null || row.Stop > from || row.Stop == row.Start && row.Start >= from)) rows.Add(row);
        }
    }

    /// Which browser and profile a browser run read.
    internal static (string? Browser, string? Profile) Profile(FactStream.Run run)
    {
        if (run.Config == null) return default;
        using var config = JsonDocument.Parse(run.Config);
        return (Property("browser"), Property("profileId"));

        string? Property(string name) => config.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    private static void Query(Utf8JsonWriter json, string source, FactStream stream, long from, long to)
    {
        var (runs, rows) = Read(source, stream, from, to);
        var profiles = new Dictionary<long, (string? Browser, string? Profile)>();
        foreach (var row in rows)
        {
            var run = runs[row.Run];
            json.WriteStartObject();
            json.WriteString("scope", row.Scope);
            json.WriteString("mode", row.Mode);
            json.WriteNumber("started_at_utc_ms", row.Start);
            Number("stopped_at_utc_ms", row.Stop);
            json.WriteString("evidence", row.Kind);
            json.WriteString("detail", row.Detail);
            json.WriteNumber("run_id", row.Run);
            Number("confirmed_until_utc_ms", run.Confirmed);
            if (source == "browser")
            {
                if (!profiles.TryGetValue(run.Id, out var profile)) profiles[run.Id] = profile = Profile(run);
                json.WriteString("profile_id", profile.Profile);
                json.WriteString("browser", profile.Browser);
            }
            json.WriteEndObject();
        }

        void Number(string name, long? value)
        {
            if (value.HasValue) json.WriteNumber(name, value.Value);
            else json.WriteNull(name);
        }
    }

    private static long CeilingMilliseconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        var milliseconds = Math.DivRem(ticks, TimeSpan.TicksPerMillisecond, out var remainder);
        return milliseconds + (remainder > 0 ? 1 : 0);
    }
}
