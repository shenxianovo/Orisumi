using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Orisumi.Core;

namespace Orisumi.Desktop;

internal sealed partial class WindowsInstallation(Instance instance) : IDesktopInstallation
{
    internal const string SupervisorExecutable = "orisumi-supervisor.exe";
    internal const string AppExecutable = "orisumi-app.exe";
    internal const string WindowExecutable = "orisumi-window.exe";

    private string Retired => Path.Combine(instance.Store.App, ".retired");
    public string HostExecutable(string directory) => Store.HostExecutableIn(directory);
    public CommandProcess RunHost => RunProcess.RunCommand;

    public async Task VerifyHost(string directory, bool requireReleaseCertificate, CancellationToken token)
    {
        var supervisor = Path.Combine(directory, SupervisorExecutable);
        if (!File.Exists(supervisor)) throw new FileNotFoundException($"缺少托管程序：{supervisor}");
        var app = Path.Combine(directory, AppExecutable);
        if (!File.Exists(app)) throw new FileNotFoundException($"缺少托盘程序：{app}", app);
        if ((await ProgramDescription.Read(HostExecutable(directory), [], token)).Name != "host")
            throw new InvalidDataException($"无效的宿主：{directory}");
    }

    public async Task ExtractPackage(string archive, string directory, CancellationToken token)
    {
        using var errors = new StringWriter();
        var exit = await RunProcess.Run(Path.Combine(Environment.SystemDirectory, "tar.exe"),
            ["-xf", archive, "-C", DirectoryPaths.Resolve(directory)], TextWriter.Null, token, errors: errors); // tar.exe refuses to extract through a symlink.
        token.ThrowIfCancellationRequested();
        if (exit != 0) throw new InvalidDataException($"{archive}: {errors}");
    }

    public void CleanRetired()
    {
        if (!Directory.Exists(Retired)) return;
        foreach (var path in Directory.EnumerateDirectories(Retired))
        {
            try { DirectoryPaths.DeleteTreeWithSegments(new(path)); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 or 145) { }
            catch (UnauthorizedAccessException) when (Directory.Exists(path)) { } // Windows maps deletion of a mapped image to access denied.
        }
    }

    public Action ActivateDirectory(string staged, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (!Directory.Exists(destination))
        {
            Directory.Move(staged, destination);
            return () => Directory.Move(destination, staged);
        }
        Directory.CreateDirectory(Retired);
        EndWindows(destination);
        var previous = Path.Combine(Retired, Guid.NewGuid().ToString("N"));
        Directory.Move(destination, previous);
        try { Directory.Move(staged, destination); }
        catch { Directory.Move(previous, destination); throw; }
        return () =>
        {
            // The replacement can already be executing when a later component fails.
            Directory.Move(destination, Path.Combine(Retired, Guid.NewGuid().ToString("N")));
            Directory.Move(previous, destination);
        };
    }

    // An open window keeps files under host\window open, and Windows then refuses to move the host directory. The
    // window only shows state, so ending it loses nothing; the person reopens it from the tray.
    private static void EndWindows(string directory)
    {
        var resolved = DirectoryPaths.Resolve(directory); // Paths can reach the same directory through a link, as AppData does on windows-pc.
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(WindowExecutable)))
        {
            using (process)
            {
                string? path;
                try { path = process.MainModule?.FileName; }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException) { continue; } // Gone or not ours.
                if (path is null || !DirectoryPaths.Contains(resolved, DirectoryPaths.Resolve(Path.GetDirectoryName(path)!))) continue;
                process.Kill();
                process.WaitForExit();
            }
        }
    }

    public Task<ILoginRegistration> PrepareLogin(CancellationToken token) =>
        Task.FromResult<ILoginRegistration>(new WindowsLoginRegistration(WindowsScheduledTask.App(instance), token));
    public void LinkCommand()
    {
        if (instance.Name != "prod") return;
        using var environment = Registry.CurrentUser.CreateSubKey("Environment");
        const string name = "Path";
        var raw = environment.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw is not (null or string)) throw new InvalidDataException(@"HKCU\Environment\Path 不是字符串。");
        var directory = Path.GetDirectoryName(instance.Store.HostExecutable)!;
        var updated = WindowsPath.Append((string?)raw, directory, Environment.ExpandEnvironmentVariables);
        if (updated is null) return;
        environment.SetValue(name, updated, raw is null ? RegistryValueKind.ExpandString : environment.GetValueKind(name));

        const int HWND_BROADCAST = 0xffff, WM_SETTINGCHANGE = 0x001a, SMTO_ABORTIFHUNG = 0x0002;
        SendMessageTimeoutW(HWND_BROADCAST, WM_SETTINGCHANGE, 0, "Environment", SMTO_ABORTIFHUNG, 5000, out _);
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeoutW(nint window, uint message, nuint wParam, string lParam,
        uint flags, uint timeout, out nuint result);
}
