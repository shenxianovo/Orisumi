using System.CommandLine;
using System.CommandLine.Invocation;
using Orisumi.Core;

namespace Orisumi.Cli;

// Installed programs and unpacked archives have the same layout. An unchanged binary can span several releases.
internal sealed class ShowVersion(string directory, string identity, TextWriter output) : SynchronousCommandLineAction
{
    internal static string Display(ReleaseManifest? manifest, string build) =>
        manifest?.DisplayVersion() ?? (build == "dev" ? "dev" : $"dev · {build[..Math.Min(8, build.Length)]}");

    public override int Invoke(ParseResult parseResult)
    {
        for (var dir = new DirectoryInfo(directory); dir?.Parent is { } parent; dir = parent)
        {
            if (dir.Name != "host") continue;
            var path = Path.Combine(parent.FullName, ReleaseManifest.FileName);
            if (!File.Exists(path)) continue;
            output.WriteLine(ReleaseManifest.Read(path).DisplayVersion());
            return 0;
        }
        output.WriteLine(Display(null, identity));
        return 0;
    }
}
