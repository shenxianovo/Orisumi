using Orisumi.Core;

namespace Orisumi.Capture.Storage;

public sealed record DatabaseHost(string? Platform, string? HardwareUuid, string? MachineGuid = null)
{
    public string DeviceKey(string? streamId)
    {
        if (Platform is not null && HostIdentity.DeviceUuid(Platform, HardwareUuid) is { } uuid)
            return $"{Platform}:{(Platform == "windows" ? uuid.ToUpperInvariant() : uuid)}";
        if (Platform == "windows" && MachineGuid is not null)
            return $"windows:machine-guid:{MachineGuid.ToUpperInvariant()}";
        if (streamId is null) throw new InvalidDataException("No host identifier or stream ID for device key");
        return $"db:{streamId}";
    }

    public bool IsThisHost(HostIdentity host) =>
        Platform is null || host.MatchesDatabase(Platform, HardwareUuid, MachineGuid);
}
