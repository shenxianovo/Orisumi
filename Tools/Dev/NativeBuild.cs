using Orisumi.Core;

namespace Orisumi.Dev;

internal sealed class NativeBuild(string checkout, string component, string version, string identity, string rid,
    string dotnet, SemaphoreSlim slots, CancellationToken token)
{
    internal async Task Run(Func<Task> compile)
    {
        await slots.WaitAsync(token);
        try { await compile(); }
        finally { slots.Release(); }
    }

    internal Task PublishAot(string project, string publish) => Run(async () =>
    {
        // Even unrelated collectors restore and build the same project references.
        var artifacts = Directory.CreateTempSubdirectory("orisumi-obj-");
        try
        {
            using var build = new StringWriter();
            using var errors = new StringWriter();
            var code = await RunProcess.Run(dotnet,
                ["publish", project, "-c", "Release", "-r", rid, "-p:PublishAot=true",
                    $"-p:Version={version}", $"-p:OrisumiIdentity={identity}",
                    "-p:IncludeSourceRevisionInInformationalVersion=false", "-p:TreatWarningsAsErrors=true", "-warnaserror",
                    "-tl:off", "--artifacts-path", artifacts.FullName, "-o", publish],
                build, token, directory: checkout, errors: errors);
            await Console.Out.WriteAsync(build.ToString() + errors);
            token.ThrowIfCancellationRequested();
            if (code != 0) throw new IOException($"{component}: AOT publish exited with code {code}");
        }
        finally { artifacts.Delete(recursive: true); }
    });
}
