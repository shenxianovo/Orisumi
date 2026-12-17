using Orisumi.Core;

namespace Orisumi.Dev;

internal static class SourceLauncher
{
    internal static string? BuiltCheckout()
    {
        var checkout = Repository.Find(AppContext.BaseDirectory);
        return checkout is not null && DirectoryPaths.Contains(Path.Combine(checkout, Path.GetDirectoryName(Repository.DevProject)!), AppContext.BaseDirectory)
            ? checkout : null;
    }

    internal static async Task<int?> TryRun(string[] arguments)
    {
        // The packaged launcher always delegates to the checkout build.
        if (BuiltCheckout() is not null) return null;

        var root = Repository.Require();
        return await RunProcess.WithCancellation(async token =>
        {
            var (code, assembly) = await Build(Path.Combine(root, Repository.DevProject), token);
            return code != 0 ? code : await RunProcess.Run(RunProcess.Dotnet, [assembly, .. arguments], output: null, token);
        });
    }

    // Keep build diagnostics on stderr and obtain TargetPath from this same evaluation.
    internal static async Task<(int Code, string Assembly)> Build(string project, CancellationToken token)
    {
        var result = Path.GetTempFileName();
        try
        {
            var code = await RunProcess.Run(RunProcess.Dotnet, ["msbuild", project, "-restore", "-target:Build",
                "-property:Configuration=Debug", "-nologo", "-verbosity:quiet", "-consoleLoggerParameters:NoSummary",
                "-tl:off", "-getProperty:TargetPath", $"-getResultOutputFile:{result}"], Console.Error, token);
            if (code != 0) return (code, "");
            var assembly = (await File.ReadAllTextAsync(result, token)).Trim();
            return File.Exists(assembly) ? (0, assembly) : throw new IOException($"构建未生成可运行的程序：{project}");
        }
        finally { File.Delete(result); }
    }
}
