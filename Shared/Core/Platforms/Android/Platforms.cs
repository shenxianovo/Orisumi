using Android.App;

namespace Orisumi.Core;

internal static partial class Platforms
{
    internal const string CurrentRid = "android-arm64";
}

public sealed partial class Instance
{
    private static partial string ApplicationSupport(string folder) =>
        Path.Combine(Application.Context.FilesDir!.AbsolutePath, folder);
}

public sealed partial class Store
{
    // The package manager owns the executable. There is no desktop release tree.
    internal static partial string HostExecutableIn(string release) => Application.Context.PackageCodePath!;
}
