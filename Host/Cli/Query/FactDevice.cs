using Orisumi.Capture.Segments;
using Orisumi.Core;
using Orisumi.Capture.Storage;

namespace Orisumi.Cli;

internal sealed class FactDevice(string key, FactStream first, string source)
{
    internal string Key { get; } = key;
    internal DatabaseHost Host { get; } = first.Host;
    internal string Platform { get; } = first.Host.Platform ?? source;
    internal string? Name { get; private set; }
    internal Dictionary<string, List<FactStream>> Sources { get; } = [];
    private long nameAt = long.MinValue;

    internal static IEnumerable<FactDevice> Read(Store store, string[]? sources = null)
    {
        var devices = new Dictionary<string, FactDevice>(StringComparer.Ordinal);
        foreach (var source in store.FactSources().Where(s => sources is not { Length: > 0 } || sources.Contains(s)))
        foreach (var stream in FactStream.Read(store, source))
        {
            var key = stream.Host.DeviceKey(stream.Id);
            if (!devices.TryGetValue(key, out var device)) devices.Add(key, device = new(key, stream, source));
            if (!device.Sources.TryGetValue(source, out var streams)) device.Sources.Add(source, streams = []);
            streams.Add(stream);
            foreach (var r in SegmentRows.Read(stream.Paths, "SELECT started_at,host_json FROM _runs WHERE host_json IS NOT NULL"))
                if (SegmentFolder.ObservedHostName(r.Text(1), r.GetInt64(0)) is { } observation && observation.At > device.nameAt)
                    (device.nameAt, device.Name) = observation;
        }
        return devices.Values;
    }
}
