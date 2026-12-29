namespace Orisumi.Core;

public enum HostMatch { Unknown, Local, Foreign }

// Host identifiers as the platform reports them; unreadable values are null. Which device they belong to is
// read out later (overview/devices.mdx). Native helpers receive these values instead of reading them again.
public sealed partial record HostIdentity(string Platform, string? HardwareUuid, string? HostName, string? Model,
    string? OsVersion, string? OsBuild, string? BootId, long? UserId, string? UserName, string? MachineGuid = null, string? UserSid = null)
{
    public static partial HostIdentity Read();

    public static bool IsKnownPlatform(string? platform) => platform is "macos" or "windows" or "android";

    public bool MatchesDatabase(string platform, string? hardwareUuid, string? machineGuid) =>
        CompareDatabase(platform, hardwareUuid, machineGuid) == HostMatch.Local;

    public HostMatch CompareDatabase(string platform, string? hardwareUuid, string? machineGuid)
    {
        if (Platform != platform) return HostMatch.Foreign;
        if (DeviceUuid(Platform, HardwareUuid) is { } hardware)
            return Compare(hardware, DeviceUuid(platform, hardwareUuid));
        if (Platform == "windows" && !string.IsNullOrWhiteSpace(MachineGuid))
            return Compare(MachineGuid, machineGuid);
        return HostMatch.Unknown;

        static HostMatch Compare(string local, string? other) =>
            string.IsNullOrWhiteSpace(other) ? HostMatch.Unknown :
            string.Equals(local, other, StringComparison.OrdinalIgnoreCase) ? HostMatch.Local : HostMatch.Foreign;
    }

    public static string? DeviceUuid(string platform, string? uuid) =>
        string.IsNullOrWhiteSpace(uuid) || platform == "windows" && (uuid == "00000000-0000-0000-0000-000000000000" ||
            string.Equals(uuid, "FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF", StringComparison.OrdinalIgnoreCase)) ? null : uuid;
}
