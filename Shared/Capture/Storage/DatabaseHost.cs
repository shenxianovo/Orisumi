using Orisumi.Core;

namespace Orisumi.Capture.Storage;

public sealed record DatabaseHost(string Platform, string? HardwareUuid, string? MachineGuid = null)
{
    public string DeviceKey(string? streamId) =>
        TryDeviceKey(streamId) ?? throw new InvalidDataException("No host identifier or stream ID for device key");

    public string? TryDeviceKey(string? streamId)
    {
        if (HostIdentity.DeviceUuid(Platform, HardwareUuid) is { } uuid)
            return $"{Platform}:{(Platform == "windows" ? uuid.ToUpperInvariant() : uuid)}";
        if (Platform == "windows" && MachineGuid is not null)
            return $"windows:machine-guid:{MachineGuid.ToUpperInvariant()}";
        return streamId is null ? null : $"db:{streamId}";
    }

    public bool IsThisHost(HostIdentity host) =>
        host.MatchesDatabase(Platform, HardwareUuid, MachineGuid);
}
