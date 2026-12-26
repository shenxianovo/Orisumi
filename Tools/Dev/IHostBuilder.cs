using Orisumi.Core;

namespace Orisumi.Dev;

internal interface IHostBuilder
{
    CommandProcess Run { get; }

    Task Complete(string checkout, string directory, string instance, string? version, string identity, CancellationToken token);
}
