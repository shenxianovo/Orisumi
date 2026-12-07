using System.Reflection;

namespace Orisumi.Capture.Hosting;

// The collector program the shared capture code runs for: its source name and version.
public sealed class Collector(string source, Assembly assembly)
{
    public string Source { get; } = source;
    public string Version { get; } = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
}
