using System.Text.Json;
using Orisumi.Core;

namespace Orisumi.Cli;

// Which hosts are one device and what it is called. A host no rule lists stays a device of its own.
internal sealed class DeviceRules(Dictionary<string, DeviceRules.Rule> hosts)
{
    internal sealed record Rule(string Id, string? Name);

    internal static DeviceRules Read(Store store) =>
        RulesCommand.Body(store, "rule/devices") is { } json ? Parse(json) : new([]);

    internal Rule? For(string host) => hosts.GetValueOrDefault(host);

    internal static DeviceRules Parse(string json)
    {
        var index = 0;
        try
        {
            using var document = JsonDocument.Parse(json.TrimStart('\uFEFF'));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Array)
                throw new JsonException("devices 必须是数组。");
            var hosts = new Dictionary<string, Rule>(StringComparer.Ordinal);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in devices.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("hosts", out var list) ||
                    list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
                    throw new JsonException("hosts 必须是非空数组。");
                var members = list.EnumerateArray().Select(h => Text(h, "hosts")).ToArray();
                var id = entry.TryGetProperty("id", out var given) ? Text(given, "id") : members[0];
                // An ID in the form of a host key would silently pull in a host the rule does not list.
                if (id.Contains(':') && !members.Contains(id)) throw new JsonException($"id 不能是没列在 hosts 里的主机键：{id}");
                if (!ids.Add(id)) throw new JsonException($"id 重复：{id}");
                // A device has one desktop timeline, read from the source of its platform.
                if (members.Select(h => h.Split(':', 2)[0]).Where(p => p != "db").Distinct().Count() > 1)
                    throw new JsonException("不同平台的主机不能合成一台设备。");
                var rule = new Rule(id, entry.TryGetProperty("name", out var name) ? Text(name, "name") : null);
                foreach (var host in members)
                    if (!hosts.TryAdd(host, rule)) throw new JsonException($"主机重复：{host}");
                index++;
            }
            return new(hosts);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"rule/devices 规则索引 {index}：{error.Message}", error);
        }

        static string Text(JsonElement value, string field) =>
            value.ValueKind == JsonValueKind.String && value.GetString() is { } text && text.Trim().Length > 0
                ? text : throw new JsonException($"{field} 必须是非空字符串。");
    }
}
