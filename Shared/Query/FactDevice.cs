using System.Text.Json;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

internal sealed class FactDevice(string key, string? name, FactStream first)
{
    internal string Key { get; } = key;
    internal string Platform { get; } = first.Host.Platform;
    internal bool IsPhone => Platform == "android";
    internal string? Name { get; private set; } = name;
    internal Dictionary<string, List<FactStream>> Sources { get; } = [];
    // A name given by a rule outranks every observed host name.
    private long nameAt = name == null ? long.MinValue : long.MaxValue;

    internal bool IsThisHost(HostIdentity host) => Sources.Values.Any(streams => streams.Any(s => s.Host.IsThisHost(host)));

    internal static FactStream[] Streams(IEnumerable<FactDevice> devices, string source) =>
        [.. devices.SelectMany(d => d.Sources.GetValueOrDefault(source) ?? []).OrderBy(s => s.Id, StringComparer.Ordinal)];

    internal static Dictionary<(string Source, string Stream), FactDevice> ByStream(IEnumerable<FactDevice> devices) =>
        (from device in devices
         from source in device.Sources
         from stream in source.Value
         select (source.Key, stream.Id, device)).ToDictionary(item => (item.Key, item.Id), item => item.device);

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
            if (!devices.TryGetValue(key, out var device)) devices.Add(key, device = new(key, rule?.Name, stream));
            if (!device.Sources.TryGetValue(source, out var streams)) device.Sources.Add(source, streams = []);
            streams.Add(stream);
            foreach (var r in SegmentRows.Read(stream.Paths, "SELECT started_at,host_json FROM _runs WHERE host_json IS NOT NULL"))
                if (r.GetInt64(0) > device.nameAt && ObservedHostName(r.GetString(1)) is { } observed)
                    (device.nameAt, device.Name) = (r.GetInt64(0), observed);
        }
        return devices.Values;
    }

    private static string? ObservedHostName(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("hostName", out var name) &&
            name.GetString() is { Length: > 0 } text ? text : null;
    }
}
