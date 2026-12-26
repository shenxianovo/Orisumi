using System.Reflection;
using Orisumi.Core;

namespace Orisumi.Capture.Hosting;

// The collector program the shared capture code runs for.
public sealed class Collector(string source, Assembly assembly)
{
    public string Source { get; } = source;
    public string Identity { get; } = BuildIdentity.Read(assembly);
}
