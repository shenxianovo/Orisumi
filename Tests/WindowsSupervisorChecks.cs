#:project ../Shared/Desktop/Orisumi.Desktop.csproj
#:project ../Shared/Capture/Orisumi.Capture.csproj
#:property AssemblyName=WindowsSupervisorChecks
#:property PublishAot=false

using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Desktop;
using Orisumi.Core;

if (args is ["hold", var held])
{
    // Stands in for the window: WinUI keeps files under host\window open, which blocks moving the host directory.
    using var file = File.Open(held, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
    Console.WriteLine("holding");
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return 0;
}
if (args is ["ignore-stop"])
{
    Console.WriteLine("ignoring stop");
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return 0;
}
if (args is ["fixture", var marker])
{
    return await RunProcess.WithCancellation(async token =>
    {
        Console.WriteLine(marker);
        Console.Error.WriteLine("stderr " + marker);
        try { await Task.Delay(Timeout.Infinite, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        Console.WriteLine("stopped " + marker);
        return 0;
    });
}

var temp = Directory.CreateTempSubdirectory("orisumi-supervisor-");
var instance = Instance.Create(temp.FullName, "test_supervisor");
var store = instance.Store;
var files = new JobFiles(store);
var supervisor = Path.GetFullPath("Host/Platforms/Windows/Supervisor/bin/Debug/net11.0/orisumi-supervisor.exe");
var claude = Path.GetFullPath("Collectors/Claude/bin/Debug/net11.0/orisumi-claude.exe");
var config = temp.CreateSubdirectory("fixture Claude config").FullName;
Directory.CreateDirectory(Path.Combine(config, "projects"));
var fixture = Spec("fixture", [RunProcess.Dotnet, Assembly.GetExecutingAssembly().Location, "fixture", "one"]);
var actual = Spec("claude", [claude, "--store", store.Root, "capture"]);
Process? host = null;
try
{
    Check(ChromeExtension.Id(@"c:\路径\My Ext") == "kdflinljnednibelfnmccpbalmoehcno" &&
        ChromeExtension.Id(@"C:\路径\My Ext\") == "epfmihnfmhabmgmpfajbeelgnionchgh" &&
        ChromeExtension.Id(@"c:\MYEXT~1") == "fcdijjoooijcgfgfpnpfoogogmkpmkid", "Windows extension ID path bytes");
    Set("fixture", fixture);
    Set("claude", actual);
    host = Start();
    var first = await Running("fixture");
    await Until(() => Log(fixture.StandardOutput).Contains("one") && Log(fixture.StandardError).Contains("stderr one"), "redirected logs");
    using (var duplicate = Start())
    {
        await duplicate.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(duplicate.ExitCode != 0 && !host.HasExited, "exclusive supervisor lock");
    }
    var initial = await Running("claude");
    await Until(() => Count("confirmed_until_utc_ms IS NOT NULL") == 1, "initial Claude run");
    using (var child = Process.GetProcessById(initial.Pid!.Value))
    {
        child.Kill();
        await child.WaitForExitAsync();
    }
    await Until(() => files.Status().GetValueOrDefault("claude") is { State: "waiting", LastExitCode: not null }, "waiting after crash");
    var restarted = await Running("claude", initial.Pid);
    var delta = restarted.StartedAtUtcMs - initial.StartedAtUtcMs;
    Check(delta is >= 9900 and <= 20000, $"crash throttle: {delta}ms");
    await Until(() => Count("confirmed_until_utc_ms IS NOT NULL AND stop_reason IS NULL AND stopped_at_utc_ms IS NULL") == 2, "unconfirmed killed run");
    Set("claude", null);
    await Until(() => !files.Status().ContainsKey("claude") && Count("stop_reason='completed' AND stopped_at_utc_ms IS NOT NULL") == 1, "graceful Claude stop");
    var changed = fixture with { Command = [.. fixture.Command[..^1], "two"] };
    Set("fixture", changed);
    var replacement = await Running("fixture", first.Pid);
    await Until(() => Log(fixture.StandardOutput).Contains("stopped one") && Log(fixture.StandardOutput).Contains("two"), "append logs across desired changes");
    Check(replacement.Hash == JobFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(changed, JobJson.Default.JobSpec)), "applied hash");
    using (var child = Process.GetProcessById(replacement.Pid!.Value))
    {
        host.Kill();
        await host.WaitForExitAsync();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(!files.Alive(), "job ends children with supervisor");
    }
    host.Dispose();
    host = Start();
    await Running("fixture", replacement.Pid);
    Set("fixture", null);
    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    Check(host.ExitCode == 0 && !files.Alive() && files.Status().Count == 0, "empty desired set exits cleanly");
    var supervisorOut = Path.Combine(store.Logs, "supervisor.out.log");
    var supervisorErr = Path.Combine(store.Logs, "supervisor.err.log");
    var history = Log(supervisorOut);
    Check(history.Contains($"claude started pid={initial.Pid}") && history.Contains($"claude exited pid={initial.Pid} code=") &&
        history.Contains("claude restarting") && history.Contains($"claude started pid={restarted.Pid}") &&
        history.Contains($"fixture exited pid={first.Pid} code=0") && history.Contains("fixture restarting: configuration changed") &&
        history.Contains("exiting: no desired jobs"), "supervisor lifecycle and child logs");

    host.Dispose();
    Set("fixture", Spec("fixture", [RunProcess.Dotnet, Assembly.GetExecutingAssembly().Location, "ignore-stop"]));
    host = Start();
    var stubborn = await Running("fixture");
    await Until(() => Log(fixture.StandardOutput).Contains("ignoring stop"), "unresponsive child started");
    Set("fixture", null);
    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
    history = Log(supervisorOut);
    Check(history.Contains($"fixture force-killing pid={stubborn.Pid}") && history.Contains($"fixture exited pid={stubborn.Pid} code="),
        "forced stop records the kill and exit code");
    host.Dispose();
    JobFiles.Write(files.Desired("fixture"), "{"u8.ToArray());
    host = Start();
    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    Check(host.ExitCode != 0 && Log(supervisorErr).Contains("JsonException"), "invalid job logs the exception before exit");
    Set("fixture", null);
    await CheckExtractThroughSymlink();
    await CheckActivateWithOpenWindow();
    await CheckCaptureTask();
    await CheckStopEventCallbackMayDispose();
    await CheckSessionEndRecordsStop();
    Console.WriteLine("PASS: status, append logs, lock, throttle, crash and graceful run records, desired changes, job lifetime and empty exit");
    return 0;
}
finally
{
    if (host is { HasExited: false }) { host.Kill(); await host.WaitForExitAsync(); }
    host?.Dispose();
    SqliteConnection.ClearAllPools();
    temp.Delete(true);
}

// windows-pc's %TEMP% sits under a directory symlink, and tar.exe refuses to extract through one.
async Task CheckExtractThroughSymlink()
{
    var real = temp.CreateSubdirectory("extract real").FullName;
    var link = Path.Combine(temp.FullName, "extract link");
    Directory.CreateSymbolicLink(link, real);
    var archive = Path.Combine(temp.FullName, "package.tar.gz");
    var source = temp.CreateSubdirectory("package source");
    File.WriteAllText(Path.Combine(source.FullName, "manifest.json"), "{}");
    await using (var file = File.Create(archive))
    await using (var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest))
        await System.Formats.Tar.TarFile.CreateFromDirectoryAsync(source.FullName, gzip, includeBaseDirectory: false);
    var destination = Directory.CreateDirectory(Path.Combine(link, "release")).FullName;
    await new WindowsInstallation(instance).ExtractPackage(archive, destination, default);
    Check(File.ReadAllText(Path.Combine(real, "release", "manifest.json")) == "{}", "extracts a package through a directory symlink");
}

// Replacing the host ends this instance's open window first; a window of another instance keeps running.
async Task CheckActivateWithOpenWindow()
{
    var built = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
    Process Window(string host)
    {
        var directory = Path.Combine(host, "window");
        foreach (var file in Directory.EnumerateFiles(built, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(directory, Path.GetRelativePath(built, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        var executable = Path.Combine(directory, WindowsInstallation.WindowExecutable);
        File.Move(Path.Combine(directory, "WindowsSupervisorChecks.exe"), executable);
        var process = Process.Start(new ProcessStartInfo(executable, ["hold", Path.Combine(directory, "held")])
            { UseShellExecute = false, RedirectStandardOutput = true })!;
        Check(process.StandardOutput.ReadLine() == "holding", "window stand-in holds a file");
        return process;
    }
    var mine = Instance.Create(Path.Combine(temp.FullName, "activate"), "test_" + Guid.NewGuid().ToString("N"));
    var host = Path.Combine(mine.Store.App, "host");
    var other = temp.CreateSubdirectory("other-instance-host").FullName;
    using var open = Window(host);
    using var unrelated = Window(other);
    try
    {
        var staged = Directory.CreateDirectory(Path.Combine(mine.Store.App, "staged")).FullName;
        File.WriteAllText(Path.Combine(staged, "marker"), "new");
        new WindowsInstallation(mine).ActivateDirectory(staged, host);
        Check(File.ReadAllText(Path.Combine(host, "marker")) == "new" && open.HasExited && !unrelated.HasExited,
            "replacing the host ends only this instance's window");
    }
    finally
    {
        foreach (var process in new[] { open, unrelated }) if (!process.HasExited) { process.Kill(); process.WaitForExit(); }
    }
}

// A cancellation continuation can run on the stop-event callback and reach CaptureLifetime.Dispose there,
// which must not wait for the callback it is running on.
async Task CheckStopEventCallbackMayDispose()
{
    using var cancellation = new CancellationTokenSource();
    var termination = RunProcess.RegisterTermination(cancellation);
    var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    cancellation.Token.Register(() => { termination.Dispose(); disposed.SetResult(); });
    using (var stop = EventWaitHandle.OpenExisting($@"Local\Orisumi.Stop.{Environment.ProcessId}")) stop.Set();
    try { await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (TimeoutException) { throw new Exception("disposing the termination from its own cancellation deadlocked"); }
    Console.WriteLine("PASS: the stop event cancels without deadlocking a disposal that runs on its callback");
}

// At logoff or shutdown a collector may be terminated as soon as WM_ENDSESSION returns, so its run must end first.
async Task CheckSessionEndRecordsStop()
{
    var completed = Count("stop_reason='completed'");
    var confirmed = Count("confirmed_until_utc_ms IS NOT NULL");
    var start = new ProcessStartInfo(claude, ["--store", store.Root, "capture"]) { UseShellExecute = false, CreateNoWindow = true };
    start.Environment["CLAUDE_CONFIG_DIR"] = config;
    using var child = Process.Start(start)!;
    try
    {
        nint window = 0;
        var timer = Stopwatch.StartNew();
        while ((window = SessionWindows.Find(child.Id)) == 0 || Count("confirmed_until_utc_ms IS NOT NULL") == confirmed)
        {
            if (child.HasExited || timer.Elapsed.TotalSeconds > 20) throw new Exception($"collector session window: exited={child.HasExited}");
            await Task.Delay(75);
        }
        Check(SessionWindows.Send(window, 0x11, 0, 0x80000000) == 1, "the collector allows the session to end");
        SessionWindows.Send(window, 0x16, 1, 0x80000000); // WM_ENDSESSION, ENDSESSION_LOGOFF
        Check(Count("stop_reason='completed'") == completed + 1, "the run is completed before WM_ENDSESSION returns");
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }
    finally
    {
        if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
    }
    Console.WriteLine("PASS: a session end completes the collector's run before letting the session end");
}

async Task CheckCaptureTask()
{
    const int fileMissing = unchecked((int)0x80070002), pathMissing = unchecked((int)0x80070003);
    const int denied = unchecked((int)0x80070005), failed = unchecked((int)0x80004005);
    Check(WindowsScheduledTask.Found(0) && !WindowsScheduledTask.Found(fileMissing) && !WindowsScheduledTask.Found(pathMissing), "scheduler lookup HRESULTs");
    foreach (var hr in new[] { denied, failed })
    {
        try { WindowsScheduledTask.Found(hr); }
        catch (Exception error) when (error.HResult == hr) { continue; }
        throw new Exception($"Expected scheduler failure 0x{hr:X8}");
    }

    // Exercise the actual native GetFolder call without altering Task Scheduler.
    var probe = Instance.Create(Path.Combine(temp.FullName, "probe"), "test_" + Guid.NewGuid().ToString("N"));
    Check(WindowsScheduledTask.Capture(probe).Query(default) is null, "read-only COM lookup of an absent instance");

    var task = new FixtureCaptureTask(() => { host?.Dispose(); host = Start(); });
    var jobs = new WindowsCollectorJobs(instance, task);
    await jobs.Set("fixture", fixture, default);
    await jobs.StopAll(default);
    await jobs.Set("fixture", fixture, default);
    await jobs.StopAll(default);
    Check(task.Edits.SequenceEqual(["Register", "Start", "Start"]),
        "the task stays registered after the last collector stops, so a limited token can start capture again");

    // A task from before collectors ran elevated is registered again; a limited token is refused before anything changes.
    task.Xml = WindowsTaskDefinition.Capture("S-1-5-21-100", "supervisor.exe", store.Root).ToString().Replace("HighestAvailable", "LeastPrivilege");
    task.FailCreate = true;
    task.Edits.Clear();
    try { await jobs.Set("fixture", fixture, default); throw new Exception("Expected denied registration"); }
    catch (UnauthorizedAccessException error) when (error.HResult == denied && error.Message.Contains("管理员", StringComparison.Ordinal)) { }
    Check(!File.Exists(files.Desired("fixture")) && task.Edits.SequenceEqual(["Register"]), "denied registration changes no desired state");
    task.FailCreate = false;
    await jobs.Set("fixture", fixture, default);
    await jobs.StopAll(default);
    Check(task.Edits.SequenceEqual(["Register", "Register", "Start"]) && WindowsTaskDefinition.RunsElevated(task.Xml!),
        "an administrator registers the outdated task again");
}

JobSpec Spec(string name, string[] command) => new(command, store.Root, Path.Combine(store.Logs, name + ".out.log"),
    Path.Combine(store.Logs, name + ".err.log"));

Process Start()
{
    var start = new ProcessStartInfo(supervisor, ["--store", store.Root]) { UseShellExecute = false, CreateNoWindow = true };
    start.Environment["CLAUDE_CONFIG_DIR"] = config;
    return Process.Start(start)!;
}

void Set(string name, JobSpec? spec) => JobFiles.Write(files.Desired(name), spec is null ? null :
    JsonSerializer.SerializeToUtf8Bytes(spec, JobJson.Default.JobSpec));

async Task<JobStatus> Running(string name, int? previous = null)
{
    JobStatus? status = null;
    await Until(() => (status = files.Status().GetValueOrDefault(name)) is { State: "running", Pid: not null } &&
        status.Pid != previous && files.Alive(), name + " running");
    return status!;
}

async Task Until(Func<bool> condition, string description)
{
    var timer = Stopwatch.StartNew();
    while (!condition())
    {
        if (host!.HasExited || timer.Elapsed.TotalSeconds > 20)
            throw new IOException($"{description}: host exited={host.HasExited}; status={Log(files.StatusPath)}; " +
                $"fixture={Log(fixture.StandardError)}; claude={Log(actual.StandardError)}");
        await Task.Delay(75);
    }
}

long Count(string where)
{
    if (store.CurrentDatabase("claude") is not { } path) return 0;
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='capture_runs'";
    if ((long)command.ExecuteScalar()! == 0) return 0;
    command.CommandText = "SELECT COUNT(*) FROM capture_runs WHERE " + where;
    return (long)command.ExecuteScalar()!;
}

static string Log(string path) => JobFiles.Read(path) is { } bytes ? System.Text.Encoding.UTF8.GetString(bytes) : "";
static void Check(bool value, string message) { if (!value) throw new Exception(message); }

sealed class FixtureCaptureTask(Action start) : IWindowsScheduledTask
{
    public string Name => "fixture";
    public bool FailCreate { get; set; }
    public List<string> Edits { get; } = [];
    public string? Xml { get; set; }

    public ScheduledTaskState? Query(CancellationToken token) => Xml is null ? null : new(Xml, false);
    public void Register(string? definition, CancellationToken token)
    {
        Edits.Add("Register");
        if (FailCreate) throw new UnauthorizedAccessException();
        Xml = definition ?? WindowsTaskDefinition.Capture("S-1-5-21-100", "supervisor.exe", "store").ToString();
    }
    public void Start(CancellationToken token)
    {
        if (Xml is null) throw new InvalidOperationException();
        Edits.Add("Start");
        start();
    }
    public void End(CancellationToken token) => throw new InvalidOperationException();
    public void Delete(CancellationToken token) { Edits.Add("Delete"); Xml = null; }
}

static class SessionWindows
{
    private delegate bool Visit(nint window, nint data);
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool EnumWindows(Visit visit, nint data);
    [System.Runtime.InteropServices.DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [System.Runtime.InteropServices.DllImport("user32", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassNameW(nint window, System.Text.StringBuilder name, int capacity);
    [System.Runtime.InteropServices.DllImport("user32")]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nuint w, nint l, uint flags, uint timeout, out nint result);

    internal static nint Find(int pid)
    {
        nint found = 0;
        EnumWindows((window, _) =>
        {
            var name = new System.Text.StringBuilder(64);
            if (GetWindowThreadProcessId(window, out var owner) != 0 && owner == pid &&
                GetClassNameW(window, name, name.Capacity) > 0 && name.ToString() == "Static") found = window;
            return found == 0;
        }, 0);
        return found;
    }

    internal static nint Send(nint window, uint message, nuint w, long l)
    {
        if (SendMessageTimeoutW(window, message, w, (nint)l, 0, 40_000, out var result) == 0)
            throw new Exception($"SendMessage 0x{message:X} timed out or failed");
        return result;
    }
}
