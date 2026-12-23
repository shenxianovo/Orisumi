namespace Orisumi.Core;

public sealed partial class Store
{
    internal static partial string HostExecutableIn(string release) =>
        Path.Combine(release, "Orisumi.app", "Contents", "MacOS", ProgramDescription.ExecutableName("host", Platforms.CurrentRid));
}
