using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

internal sealed record SyncConfig(string? Listen = null, string[]? Peers = null, long BytesPerSecond = 2_000_000,
    string[]? Sources = null, int? SinceDays = null)
{
    internal static SyncConfig Read(Instance instance, out string? contents)
    {
        try { contents = File.ReadAllText(instance.Store.SyncConfig); }
        catch (FileNotFoundException) { contents = null; return new(); }
        var config = JsonSerializer.Deserialize(contents, SyncJson.Default.SyncConfig) ?? throw new InvalidDataException("Empty config");
        if (config.BytesPerSecond <= 0) throw new InvalidDataException("bytes_per_second must be positive");
        if (config.Sources?.Any(s => !Instance.IsName(s)) == true || config.SinceDays <= 0)
            throw new InvalidDataException("Invalid sources or since_days");
        if (config.Listen is not null) _ = config.Listener(instance.SyncPort);
        foreach (var peer in config.Peers ?? []) _ = Address(peer, instance.SyncPort);
        return config;
    }

    internal TcpListener Listener(int port)
    {
        var address = Address(Listen!, port);
        if (!IPAddress.TryParse(address.Host, out var ip)) throw new InvalidDataException("listen requires an IP address");
        return new TcpListener(ip, address.Port);
    }

    internal static (string Host, int Port) Address(string endpoint, int port)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) throw new InvalidDataException("Missing endpoint");
        if (IPAddress.TryParse(endpoint, out var ip) && !endpoint.StartsWith('[')) return (ip.ToString(), port);
        if (!Uri.TryCreate("tcp://" + endpoint, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 ||
            endpoint.Any(char.IsWhiteSpace) || endpoint.Any(c => c is '/' or '@' or '#' or '?' or '\\') || endpoint.EndsWith(':') || uri.Port == 0)
            throw new InvalidDataException("Invalid endpoint: " + endpoint);
        return (uri.IdnHost, uri.IsDefaultPort ? port : uri.Port);
    }
}
