using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Orisumi.Core;

namespace Orisumi.Desktop;

internal sealed class MacCollectorJobs(Instance instance, SystemLocations locations, Launchd.StartupTiming? timing = null) : ICollectorJobs
{
    private sealed record Snapshot(string Name, byte[]? Plist, bool Loaded, string Detail, int? ProcessId, JsonValue? Exit, long? Started)
        : SavedJob(Name, Plist is not null, Loaded, Detail, ProcessId, Exit, Started);

    public async Task<IReadOnlyDictionary<string, SavedJob>> Inspect(IEnumerable<string> sources, CancellationToken token)
    {
        var installed = ReleaseManifest.ReadInstalled(instance.Store)?.Components.Keys.AsEnumerable() ?? [];
        var names = Launchd.CaptureAgentPlists(instance, locations)
            .Select(path => Path.GetFileNameWithoutExtension(path)[instance.CaptureAgentPrefix.Length..])
            .Union(installed.Where(name => name != "host" && Platforms.Runs(name, Platforms.CurrentRid)))
            .Union(sources);
        var jobs = await Task.WhenAll(names.Select(async name =>
        {
            var path = Launchd.CaptureAgentPlist(instance, locations, name);
            var registration = File.Exists(path) ? File.ReadAllBytes(path) : null;
            var service = Launchd.Service(instance.CaptureAgentLabel(name));
            var details = await Launchd.Print(locations, service, token);
            if (details is null)
                return new Snapshot(name, registration, false, "not_loaded", null, null, null);
            var state = Launchd.Field(details, "state") ?? throw new InvalidDataException($"launchctl print {service}: missing state");
            // launchd keeps the previous exit while a restarted process runs.
            var exit = Launchd.LastExit(details);
            JsonValue? exitCode = exit switch
            {
                null => null,
                _ when long.TryParse(exit, CultureInfo.InvariantCulture, out var code) => JsonValue.Create(code),
                _ => JsonValue.Create(exit),
            };
            var pid = state == "running" ? Launchd.Pid(details) : null;
            return new Snapshot(name, registration, true, state, pid, exitCode, pid is int id ? StartedAt(id) : null);
        }));
        return jobs.ToDictionary(job => job.Source, job => (SavedJob)job, StringComparer.Ordinal);
    }

    private static long? StartedAt(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return new DateTimeOffset(process.StartTime).ToUnixTimeMilliseconds();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    public async Task<string> Set(string source, JobSpec? desired, CancellationToken token)
    {
        var path = Launchd.CaptureAgentPlist(instance, locations, source);
        await Launchd.StopAgent(path, locations, token);
        if (desired is null) return instance.CaptureAgentLabel(source);
        return await StartStopped(source, desired, token);
    }

    public async Task<string> StartStopped(string source, JobSpec desired, CancellationToken token)
    {
        var path = Launchd.CaptureAgentPlist(instance, locations, source);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(instance.Store.Logs);
        Directory.CreateDirectory(locations.Agents);
        LaunchAgent(instance, source, desired).Save(path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await Launchd.Bootstrap(locations, path, token);
        return instance.CaptureAgentLabel(source);
    }

    public Task WaitUntilRunning(IEnumerable<string> sources, CancellationToken token) =>
        Task.WhenAll(sources.Select(source => Launchd.WaitUntilRunning(locations, instance.CaptureAgentLabel(source), token, timing)));

    public Task Restore(SavedJob previous, CancellationToken token)
    {
        var job = (Snapshot)previous;
        return Launchd.Restore(Launchd.CaptureAgentPlist(instance, locations, job.Source), locations, job.Plist, job.Supervised, token);
    }

    // The new host can name or start its launchers differently, so only the collector's own command is kept.
    public async Task MoveToHost(SavedJob previous, CancellationToken token)
    {
        using var plist = new MemoryStream(((Snapshot)previous).Plist!);
        var fields = XDocument.Load(plist).Root!.Element("dict")!.Elements("key")
            .ToDictionary(key => key.Value, key => key.ElementsAfterSelf().First());
        var command = fields["ProgramArguments"].Elements().Select(argument => argument.Value).ToArray();
        if (command is [_, LaunchCommand.Name, "--", .. var collector]) command = collector;
        await Set(previous.Source, new(command, fields["WorkingDirectory"].Value,
            fields["StandardOutPath"].Value, fields["StandardErrorPath"].Value), token);
    }

    internal static XDocument LaunchAgent(Instance instance, string name, JobSpec spec)
    {
        var command = spec.Command;
        if (File.Exists(instance.Store.HostExecutable))
        {
            // A collector can be newer than the installed host, which then has no launcher for it.
            var launcher = HostBundle.CollectorLauncher(instance.Store.Host, instance.Name, name);
            command = [File.Exists(launcher) ? launcher : instance.Store.HostExecutable, LaunchCommand.Name, "--", .. command];
        }
        return Launchd.Plist(instance, new XElement("dict",
            new XElement("key", "Label"), new XElement("string", instance.CaptureAgentLabel(name)),
            new XElement("key", "ProgramArguments"), new XElement("array", command.Select(value => new XElement("string", value))),
            new XElement("key", "WorkingDirectory"), new XElement("string", spec.WorkingDirectory),
            new XElement("key", "RunAtLoad"), new XElement("true"),
            new XElement("key", "StandardOutPath"), new XElement("string", spec.StandardOutput),
            new XElement("key", "StandardErrorPath"), new XElement("string", spec.StandardError),
            new XElement("key", "KeepAlive"), new XElement("true"),
            new XElement("key", "ThrottleInterval"), new XElement("integer", 10),
            new XElement("key", "ExitTimeOut"), new XElement("integer", 30)));
    }
}
