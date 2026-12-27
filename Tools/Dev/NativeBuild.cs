using Orisumi.Core;

namespace Orisumi.Dev;

internal sealed class NativeBuild(string checkout, string? version, string identity, string rid,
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
        // Each entry project builds its own references, independently of Debug and other publishes.
        var artifacts = version is null
            ? Directory.CreateDirectory(Path.Combine(checkout, ".build", "aot", rid, Path.GetFileNameWithoutExtension(project)))
            : Directory.CreateTempSubdirectory("orisumi-obj-");
        try
        {
            using var guard = version is null ? Store.WaitLock(Path.Combine(artifacts.FullName, ".lock")) : null;
            using var build = new StringWriter();
            using var errors = new StringWriter();
            var code = await RunProcess.Run(dotnet,
                ["publish", project, "-c", "Release", "-r", rid, "-p:PublishAot=true",
                    $"-p:Version={version ?? "0.0.0"}", $"-p:OrisumiIdentity={identity}",
                    "-p:IncludeSourceRevisionInInformationalVersion=false", "-p:TreatWarningsAsErrors=true", "-warnaserror",
                    "-tl:off", "--artifacts-path", artifacts.FullName, "-o", publish],
                build, token, directory: checkout, errors: errors);
            await Console.Out.WriteAsync(build.ToString() + errors);
            token.ThrowIfCancellationRequested();
            if (code != 0) throw new IOException($"{project}: AOT publish exited with code {code}");
        }
        finally { if (version is not null) artifacts.Delete(recursive: true); }
    });
}
