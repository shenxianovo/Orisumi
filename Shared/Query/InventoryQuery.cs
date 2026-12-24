using Orisumi.Core;

namespace Orisumi.Query;

public static class InventoryQuery
{
    public sealed record DeviceInventory(string Key, string? Name, bool ThisHost, IEnumerable<SourceInventory> Sources);

    public static IEnumerable<DeviceInventory> Read(Store store)
    {
        var host = HostIdentity.Read();
        return FactDevice.Read(store).OrderByDescending(d => d.IsThisHost(host)).ThenBy(d => d.Key, StringComparer.Ordinal)
            .Select(d => new DeviceInventory(d.Key, d.Name, d.IsThisHost(host), d.Sources.Select(pair => GenericReader.Inventory(pair.Key, pair.Value))));
    }
}
