using Orisumi.Core;

namespace Orisumi.Dev;

internal interface IHostBuilder
{
    CommandProcess Run { get; }

    Task<string> Toolchain(string checkout, CancellationToken token) => Task.FromResult("");
    Task Compile(NativeBuild build, string checkout, string directory, CancellationToken token);
    Task Complete(string checkout, string directory, string instance, string? version, CancellationToken token);
}
