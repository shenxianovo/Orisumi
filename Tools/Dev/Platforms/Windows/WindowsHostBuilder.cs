using Orisumi.Core;
using Orisumi.Desktop;

namespace Orisumi.Dev;

internal sealed class WindowsHostBuilder : IHostBuilder
{
    public CommandProcess Run => RunProcess.RunCommand;

    public async Task Compile(NativeBuild build, string checkout, string directory, CancellationToken token)
    {
        // Publish independently, then merge in project order. App and Window share resources.
        var scratch = Directory.CreateTempSubdirectory("orisumi-host-");
        try
        {
            var projects = Repository.HostProjects(Platforms.CurrentRid);
            string Output(string project) => Path.Combine(scratch.FullName, Path.GetFileNameWithoutExtension(project));
            await Task.WhenAll(projects.Select(project => build.PublishAot(project, Output(project))));
            foreach (var project in projects)
            foreach (var file in Directory.EnumerateFiles(Output(project), "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(directory, Path.GetRelativePath(Output(project), file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
        finally { scratch.Delete(recursive: true); }
        foreach (var file in new[] { WindowsInstallation.SupervisorExecutable, WindowsInstallation.AppExecutable,
                     WindowsInstallation.WindowExecutable, "AppIcon.png", "text.json", "look.json", "Archivo.ttf", "Archivo-OFL.txt" })
        {
            var path = Path.Combine(directory, file);
            if (!File.Exists(path)) throw new FileNotFoundException($"缺少宿主发布文件：{path}", path);
        }
    }

    public Task Complete(string checkout, string directory, string instance, string? version, CancellationToken token) =>
        Task.CompletedTask;
}
