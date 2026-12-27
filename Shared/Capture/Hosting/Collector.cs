using System.Reflection;
using Orisumi.Core;

namespace Orisumi.Capture.Hosting;

// Collectors share the build identity of their host. Embedded runtimes may have no entry assembly.
public sealed class Collector(string source, Assembly assembly)
{
    public string Source { get; } = source;
    public string Identity { get; } = BuildIdentity.Read(Assembly.GetEntryAssembly() ?? assembly);
}
