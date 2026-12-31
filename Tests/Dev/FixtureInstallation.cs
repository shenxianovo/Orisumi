using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Desktop;
using Orisumi.Dev;

sealed class FixtureHost(CommandProcess run) : IHostBuilder
{
    public CommandProcess Run => run;
    public Task Compile(NativeBuild build, string checkout, string directory, CancellationToken token) =>
        build.PublishAot(Repository.CliProject, Path.GetDirectoryName(Store.HostExecutableIn(directory))!);

    public Task Complete(string checkout, string directory, string instance, string? version, CancellationToken token)
    {
        var numeric = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Store.HostExecutableIn(directory))!, "version"));
        if (numeric != (version ?? "0.0.0")) throw new Exception("wrong host file version");
        using var signature = new StreamWriter(File.Open(Path.Combine(directory, "signature"), FileMode.CreateNew));
        signature.Write(instance);
        return Task.CompletedTask;
    }
}

sealed class FixtureAppTask(ScheduledTaskState? previous) : IWindowsScheduledTask
{
    public string Name => "App";
    public ScheduledTaskState? State { get; private set; } = previous;
    public int Starts { get; private set; }
    public int Stops { get; private set; }
    public ScheduledTaskState? Query(CancellationToken token) => State;
    public void Register(string? xml, CancellationToken token) => State = new(xml ?? "new", State?.Active == true);
    public void Start(CancellationToken token) { Starts++; State = State! with { Active = true }; }
    public void End(CancellationToken token) { Stops++; State = State! with { Active = false }; }
    public void Delete(CancellationToken token) => State = null;
}

sealed class FixtureInstallation(ICollectorJobs? jobs = null, TextWriter? console = null) : IDesktopInstallation, ILoginRegistration
{
    // The fixture host cannot install, so `install` runs in this process.
    public List<string> Installers { get; } = [];
    public int InstallCode { get; set; }
    public List<string> StatusHosts { get; } = [];
    public int StatusCode { get; set; }

    public string HostExecutable(string directory) => Store.HostExecutableIn(directory);
    public CommandProcess RunHost => async (executable, arguments, output, token) =>
    {
        if (arguments is ["--store", var store, "capture", "status"])
        {
            StatusHosts.Add(executable);
            if (StatusCode == 0) output!.WriteLine($"status {ReleaseManifest.Read(Instance.Open(store).Store.Manifest).Version}");
            return StatusCode;
        }
        if (arguments is not ["--store", var root, "install", var release])
            return await RunProcess.RunCommand(executable, arguments, output, token);
        Installers.Add(executable);
        if (InstallCode == 0) await InstallCommand.Run(Instance.Open(root), release, jobs!, this, console ?? TextWriter.Null, token);
        return InstallCode;
    };
    public (bool ReleaseCertificate, bool CurrentLayout)? HostVerification { get; private set; }
    public Task VerifyHost(string directory, bool requireReleaseCertificate, bool requireCurrentLayout, CancellationToken token)
    {
        HostVerification = (requireReleaseCertificate, requireCurrentLayout);
        return Task.CompletedTask;
    }
    public Task<ILoginRegistration> PrepareLogin(CancellationToken token) => Task.FromResult<ILoginRegistration>(this);
    public Task Apply(CancellationToken token) => Task.CompletedTask;
    public Task Restore(CancellationToken token) => Task.CompletedTask;
    public void LinkCommand() { }

    public string? FailActivation { get; set; }
    public Action ActivateDirectory(string staged, string destination)
    {
        if (destination == FailActivation) throw new IOException("injected activation failure");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var replace = Directory.Exists(destination);
        var previous = staged + ".old";
        if (replace) Directory.Move(destination, previous);
        Directory.Move(staged, destination);
        if (replace) Directory.Move(previous, staged);
        return () =>
        {
            Directory.Move(destination, previous);
            if (replace) Directory.Move(staged, destination);
            Directory.Move(previous, staged);
        };
    }
}
