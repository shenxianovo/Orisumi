namespace Orisumi.Core;

internal static partial class Platforms
{
    internal const string CurrentRid = "linux-arm64";
}

public sealed partial class Instance
{
    private static partial string ApplicationSupport(string folder) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), folder);
}

public sealed partial class Store
{
    internal static partial string HostExecutableIn(string release) =>
        throw new PlatformNotSupportedException("The Linux server has no desktop host.");
}

// The replica creates no local observation streams or device identifier.
public sealed partial record HostIdentity
{
    public static partial HostIdentity Read() =>
        new("linux", null, Environment.MachineName, null, null, null, null, null, null);
}
