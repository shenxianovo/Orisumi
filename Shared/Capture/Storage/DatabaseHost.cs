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
        if (Platform == "windows" && !string.IsNullOrWhiteSpace(MachineGuid))
            return $"windows:machine-guid:{MachineGuid.ToUpperInvariant()}";
        return streamId is null ? null : $"db:{streamId}";
    }

    // The pointer is local evidence for this stream only. It cannot be inferred from a peer's catalog.
    private bool CurrentStream { get; init; }

    internal static DatabaseHost FromPointer(SegmentPointer pointer) =>
        new(pointer.Platform, pointer.HardwareUuid, pointer.MachineGuid) { CurrentStream = true };

    public DatabaseHost WithLocalPointer(Store store, string category, string source, string streamId)
    {
        var current = !HasIdentifier(Platform, HardwareUuid, MachineGuid) &&
            Store.ReadSegmentPointer(store.SegmentPointerFile(category, source)) is { } pointer &&
            pointer.StreamId == streamId && pointer.Platform == Platform &&
            !HasIdentifier(pointer.Platform, pointer.HardwareUuid, pointer.MachineGuid);
        return CurrentStream == current ? this : this with { CurrentStream = current };
    }

    private static bool HasIdentifier(string platform, string? hardwareUuid, string? machineGuid) =>
        HostIdentity.DeviceUuid(platform, hardwareUuid) != null ||
        platform == "windows" && !string.IsNullOrWhiteSpace(machineGuid);

    public bool IsThisHost(HostIdentity host) => host.CompareDatabase(Platform, HardwareUuid, MachineGuid) switch
    {
        HostMatch.Local => true,
        HostMatch.Unknown => CurrentStream && !HasIdentifier(Platform, HardwareUuid, MachineGuid) &&
            !HasIdentifier(host.Platform, host.HardwareUuid, host.MachineGuid),
        _ => false
    };
}
