using System.Reflection;

namespace Orisumi.Core;

public static class BuildIdentity
{
    // Packaging supplies the component tree. A plain dotnet build carries the checkout commit instead.
    public static string Read(Assembly assembly)
    {
        var identity = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "OrisumiIdentity")?.Value;
        if (!string.IsNullOrEmpty(identity)) return identity;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        return info.Contains('+') ? info[(info.LastIndexOf('+') + 1)..] : "dev";
    }
}
