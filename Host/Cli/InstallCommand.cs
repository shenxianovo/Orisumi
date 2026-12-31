using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;
using Orisumi.Desktop;

namespace Orisumi.Cli;

internal static class InstallCommand
{
    internal static async Task Run(Instance instance, string directory, ICollectorJobs jobs, IDesktopInstallation platform,
        TextWriter output, CancellationToken token)
    {
        var store = instance.Store;
        using var guard = Store.WaitLock(store.AppLock);
        var source = DirectoryPaths.Resolve(directory);
        foreach (var target in new[] { store.App, store.Install })
        {
            var resolved = DirectoryPaths.Resolve(target);
            if (DirectoryPaths.Contains(resolved, source) || DirectoryPaths.Contains(source, resolved))
                throw new ArgumentException($"发布目录必须位于实例的 app 和安装工作目录之外：{source}");
        }

        var release = ReleaseManifest.Read(Path.Combine(source, ReleaseManifest.FileName));
        release.VerifyFor(instance, Platforms.CurrentRid);
        release.VerifyLayout();
        release.VerifyFiles(source);
        SegmentContract.RequireCurrent(store);
        await VerifyHost(source, release, platform, requireReleaseCertificate: false, requireCurrentLayout: true, token);

        var installed = ReleaseManifest.ReadInstalled(store);
        platform.CleanRetired();
        var staging = Path.Combine(store.Install, "staging-" + Guid.NewGuid().ToString("N"));
        var keepStaging = false;
        var stagedHost = Path.Combine(staging, "host");
        var extension = ReleaseManifest.ExtensionDirectory(staging);
        var manifest = Path.Combine(staging, ReleaseManifest.FileName);
        try
        {
            Copy(Path.Combine(source, "host"), stagedHost, new(StringComparer.Ordinal), token);
            Copy(ReleaseManifest.ExtensionDirectory(source), extension, new(StringComparer.Ordinal), token);
            release.VerifyFiles(staging);
            ChromeExtension.Configure(extension, instance);
            (release with { InstalledAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }).Write(manifest);

            var sources = Platforms.Collectors(Platforms.CurrentRid);
            var previous = await jobs.Inspect(sources, token);
            var payloads = new Stack<Action>();
            var registrations = new Stack<(string Name, Func<CancellationToken, Task> Restore)>();
            try
            {
                payloads.Push(platform.ActivateDirectory(stagedHost, store.Host));
                payloads.Push(platform.ActivateDirectory(extension, store.BrowserExtension));

                var login = await platform.PrepareLogin(token);
                registrations.Push(("host", login.Restore));
                await login.Apply(token);
                var started = new List<string>();
                foreach (var name in sources)
                {
                    var job = previous[name];
                    var enabled = store.CollectorEnabled(name);
                    if (!job.Supervised && !job.Registered) continue;
                    if (enabled && !job.Supervised) continue;
                    registrations.Push((name, ct => jobs.Restore(job, ct)));
                    await jobs.Set(name, enabled ? JobSpec.For(store, name, release.Identity) : null, token);
                    // A collector already failing must not block the update that may fix it.
                    if (enabled && job.State == "running") started.Add(name);
                }
                await jobs.WaitUntilRunning(started, token);
                token.ThrowIfCancellationRequested();
                AtomicFile.Replace(manifest, store.Manifest);
            }
            catch
            {
                // Registrations start processes immediately. Restore their executables first.
                foreach (var restore in payloads)
                {
                    try { restore(); }
                    catch (Exception error)
                    {
                        // After an unsuccessful directory exchange the previous version can still be here.
                        keepStaging = true;
                        output.WriteLine($"无法恢复安装目录，已保留 {staging}：{error.Message}");
                    }
                }
                foreach (var (name, restore) in registrations)
                {
                    try { await restore(CancellationToken.None); }
                    catch (Exception error) { output.WriteLine($"无法恢复 {name} 的启动配置：{error.Message}"); }
                }
                throw;
            }

            platform.LinkCommand();
            output.WriteLine($"host: {(installed is null ? "new" : "installed")} {release.Identity}");
            if (installed is null) ChromeExtension.PrintLocation(instance, output);
        }
        finally
        {
            if (!keepStaging && Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    internal static async Task<string> VerifyHost(string source, ReleaseManifest release, IDesktopInstallation platform,
        bool requireReleaseCertificate, bool requireCurrentLayout, CancellationToken token)
    {
        var directory = Path.Combine(source, "host");
        await platform.VerifyHost(directory, requireReleaseCertificate, requireCurrentLayout, token);
        var executable = platform.HostExecutable(directory);
        var description = await ProgramDescription.Read(executable, [], token, platform.RunHost);
        if (description.Identity != release.Identity)
            throw new InvalidDataException($"{executable} 的 describe 与发布清单不符。");
        return executable;
    }

    private static void Copy(string source, string destination, Dictionary<string, string> copies, CancellationToken token)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(destination, entry.Name);
            if (entry.LinkTarget is not null) throw new InvalidDataException($"发布目录内包含符号链接：{entry.FullName}");
            if (entry is DirectoryInfo)
            {
                Copy(entry.FullName, path, copies, token);
                continue;
            }
            // Preserve launcher aliases without linking the installation to its source.
            using var file = File.OpenRead(entry.FullName);
            var id = FileIdentity.Of(file);
            if (copies.TryGetValue(id, out var existing)) File.CreateHardLink(path, existing);
            else
            {
                File.Copy(entry.FullName, path);
                copies.Add(id, path);
            }
        }
    }
}
