using Android.App;
using Android.OS;
using Android.Provider;

namespace Orisumi.Core;

public sealed partial record HostIdentity
{
    public static partial HostIdentity Read() =>
        new("android", Settings.Secure.GetString(Application.Context.ContentResolver, Settings.Secure.AndroidId),
            null, Build.Model, Build.VERSION.Release, Build.Display,
            Settings.Global.GetString(Application.Context.ContentResolver, Settings.Global.BootCount), null, null);
}
