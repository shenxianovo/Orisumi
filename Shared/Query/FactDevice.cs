using System.Text.Json;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Query;

internal sealed class FactDevice(string key, string? name, FactStream first, string source)
{
    internal string Key { get; } = key;
    internal string Platform { get; } = first.Host.Platform ?? source;
    internal bool IsPhone => Platform == "android";
    internal string? Name { get; private set; } = name;
    internal Dictionary<string, List<FactStream>> Sources { get; } = [];
    // A name given by a rule outranks every observed host name.
    private long nameAt = name == null ? long.MinValue : long.MaxValue;

    internal bool IsThisHost(HostIdentity host) => Sources.Values.Any(streams => streams.Any(s => s.Host.IsThisHost(host)));

    internal static IEnumerable<FactDevice> Read(Store store, string[]? sources = null)
    {
        var devices = new Dictionary<string, FactDevice>(StringComparer.Ordinal);
        var rules = DeviceRules.Read(store);
        foreach (var source in store.FactSources().Where(s => sources is not { Length: > 0 } || sources.Contains(s)))
        foreach (var stream in FactStream.Read(store, source))
        {
            var host = stream.Host.DeviceKey(stream.Id);
            var rule = rules.For(host);
            var key = rule?.Id ?? host;
            if (!devices.TryGetValue(key, out var device)) devices.Add(key, device = new(key, rule?.Name, stream, source));
            if (!device.Sources.TryGetValue(source, out var streams)) device.Sources.Add(source, streams = []);
            streams.Add(stream);
            foreach (var r in SegmentRows.Read(stream.Paths, "SELECT started_at,host_json FROM _runs WHERE host_json IS NOT NULL"))
                if (ObservedHostName(r.Text(1), r.GetInt64(0)) is { } observation && observation.At > device.nameAt)
                    (device.nameAt, device.Name) = observation;
        }
        return devices.Values;
    }

    private static (long At, string Name)? ObservedHostName(string? json, long startedAt)
    {
        if (json == null) return null;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!(root.TryGetProperty("hostName", out var name) || root.TryGetProperty("host_name", out name)) ||
            name.GetString() is not { Length: > 0 } text) return null;
        var at = root.TryGetProperty("observed_at_utc_ms", out var timestamp) && timestamp.ValueKind == JsonValueKind.Number
            ? timestamp.GetInt64() : startedAt;
        return (at, text);
    }
}
