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
        var project = Path.Combine(root, Repository.DevProject);
        return await RunProcess.WithCancellation(async token =>
        {
            // Keep build diagnostics on stderr and obtain TargetPath from this same evaluation.
            var result = Path.GetTempFileName();
            string assembly;
            try
            {
                var build = await RunProcess.Run(RunProcess.Dotnet, ["msbuild", project, "-restore", "-target:Build",
                    "-property:Configuration=Debug", "-nologo", "-verbosity:quiet", "-consoleLoggerParameters:NoSummary",
                    "-tl:off", "-getProperty:TargetPath", $"-getResultOutputFile:{result}"], Console.Error, token);
                if (build != 0) return build;
                assembly = (await File.ReadAllTextAsync(result, token)).Trim();
            }
            finally { File.Delete(result); }
            if (!File.Exists(assembly))
                throw new IOException("构建未生成可运行的 Orisumi.Dev 程序。");
            return await RunProcess.Run(RunProcess.Dotnet, [assembly, .. arguments], output: null, token);
        });
    }
}
