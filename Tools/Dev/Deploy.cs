using System.CommandLine;
using Orisumi.Desktop;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class Deploy
{
    internal static Command Create(string rid, Func<Instance, ICollectorJobs> jobs, IHostBuilder host)
    {
        var store = DevInstance.StoreOption();
        var deploy = new Command("deploy", "构建工作树，安装到开发实例并启动采集。") { store };
        deploy.SetAction((result, token) => Run(Repository.Require(), result.GetRequiredValue(store),
            rid, RunProcess.Dotnet, jobs, host, Console.Out, token));
        return deploy;
    }

    internal static async Task Run(string checkout, string root, string rid, string dotnet,
        Func<Instance, ICollectorJobs> jobs, IHostBuilder host, TextWriter output, CancellationToken token)
    {
        var instance = DevInstance.Open(root, create: true);
        var store = instance.Store;
        var temporary = Directory.CreateTempSubdirectory("orisumi-deploy-");
        try
        {
            var identity = await BuildInputs.Identity(checkout, rid, token);
            if (!ReleaseBuild.Matches(ReleaseManifest.ReadInstalled(store), rid, identity))
            {
                await ReleaseBuild.Build(checkout, temporary.FullName, instance.Name, null, rid, dotnet, token, host, identity);
                await RunHost(Store.HostExecutableIn(Path.Combine(temporary.FullName, "host")), "install", temporary.FullName);
            }
            else
            {
                using var guard = Store.WaitLock(store.AppLock);
                var current = ReleaseManifest.ReadInstalled(store);
                if (current is null || !ReleaseBuild.Matches(current, rid, identity))
                    throw new IOException("构建期间已安装的版本发生变化，请重新运行 deploy。");
                var source = await ReleaseBuild.Source(checkout, token);
                if (current.Source != source)
                {
                    var manifest = store.Manifest + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        (current with { Source = source }).Write(manifest);
                        AtomicFile.Replace(manifest, store.Manifest);
                    }
                    finally { File.Delete(manifest); }
                }
                output.WriteLine("No changes.");
            }
            if (!(await jobs(instance).Inspect([], token)).Values.Any(job => job.Supervised))
                await RunHost(store.HostExecutable, "capture", "start");
        }
        finally { temporary.Delete(recursive: true); }

        async Task RunHost(string executable, params string[] arguments)
        {
            var code = await host.Run(executable, ["--store", store.Root, .. arguments], output, token);
            token.ThrowIfCancellationRequested();
            if (code != 0) throw new IOException($"{executable} {arguments[0]} 退出码 {code}。");
        }
    }
}
