using Orisumi.Core;
using Orisumi.Desktop;

namespace Orisumi.Dev;

internal sealed class WindowsHostBuilder : IHostBuilder
{
    public CommandProcess Run => RunProcess.RunCommand;

    public Task<string> Toolchain(string checkout, CancellationToken token)
    {
        var entries = new List<string>();
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }.Where(path => path.Length > 0))
        {
            var vs = Path.Combine(root, "Microsoft Visual Studio");
            if (Directory.Exists(vs))
                foreach (var year in Directory.EnumerateDirectories(vs))
                foreach (var edition in Directory.EnumerateDirectories(year))
                {
                    var msvc = Path.Combine(edition, "VC", "Tools", "MSVC");
                    if (Directory.Exists(msvc))
                        entries.AddRange(Directory.EnumerateDirectories(msvc));
                }
            var kits = Path.Combine(root, "Windows Kits", "10", "Lib");
            if (Directory.Exists(kits))
                entries.AddRange(Directory.EnumerateDirectories(kits));
        }
        entries.Sort(StringComparer.OrdinalIgnoreCase);
        return Task.FromResult(string.Join('\0', entries));
    }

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
