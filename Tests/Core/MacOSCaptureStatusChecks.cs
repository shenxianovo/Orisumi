using Orisumi.Cli.Capture;
using Orisumi.Desktop;
using Orisumi.Core;

internal static class MacOSCaptureStatusChecks
{
    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-capture-status-");
        try
        {
            var instance = Instance.Create(Path.Combine(temp.FullName, "store '中文"), "test_status");
            var locations = new SystemLocations(Path.Combine(temp.FullName, "agents"), Path.Combine(temp.FullName, "commands"),
                Path.Combine(temp.FullName, "launchctl"));
            // The running job reports this test's own process, so its start time can be read.
            WriteExecutable(locations.Launchctl, $"""
                #!/bin/sh
                set -eu
                [ "$1" = print ] && [ "$#" = 2 ] || exit 2
                case "$2" in
                  gui/"$(/usr/bin/id -u)"/dev.orisumi.test_status.capture.*) ;;
                  *) exit 2 ;;
                esac
                case "$2" in
                  *.collecting) printf '\tstate = running\n\tpid = {Environment.ProcessId}\n\tlast exit code = 4\n' ;;
                  *.browser) printf '\tstate = running\n\tpid = {Environment.ProcessId}\n\tlast exit code = 0\n' ;;
                  *.idle) printf '\tstate = waiting\n\tlast exit code = 17\n' ;;
                  *.queued) printf '\tstate = spawn scheduled\n\tlast exit code = (never exited)\n' ;;
                  *.signaled) printf '\tstate = waiting\n\tlast terminating signal = Killed: 9\n' ;;
                  *.broken) printf 'print failed\n' >&2; exit 5 ;;
                  *) exit 113 ;;
                esac
                """);
            Directory.CreateDirectory(locations.Agents);
            var other = Instance.Create(Path.Combine(temp.FullName, "other"), "other");
            foreach (var label in new[] { instance.CaptureAgentLabel("idle"), instance.CaptureAgentLabel("queued"),
                instance.CaptureAgentLabel("signaled"), other.CaptureAgentLabel("ignored"), instance.AppAgentLabel })
                File.WriteAllText(Path.Combine(locations.Agents, label + ".plist"), "");
            var before = Entries(locations.Agents);
            var jobs = new MacCollectorJobs(instance, locations);
            var found = await jobs.Inspect(["collecting", "unloaded"], default);
            Check(found.Keys.ToHashSet().SetEquals([.. Platforms.Collectors(Platforms.CurrentRid), "collecting", "idle", "queued", "signaled", "unloaded"]), "only instance capture plists count");
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            Check(found["collecting"] is { Registered: false, Supervised: true, State: "running" } &&
                found["collecting"].Pid == Environment.ProcessId && found["collecting"].LastExitCode!.GetValue<long>() == 4 &&
                found["collecting"].StartedAtUtcMs == new DateTimeOffset(self.StartTime).ToUnixTimeMilliseconds() &&
                found["idle"] is { Registered: true, State: "waiting" } && found["idle"].LastExitCode!.GetValue<long>() == 17 &&
                found["queued"] is { State: "spawn scheduled", LastExitCode: null } &&
                found["signaled"].LastExitCode!.GetValue<string>() == "Killed: 9" &&
                found["unloaded"] is { Registered: false, Supervised: false, State: "not_loaded" }, "launchctl states, exit codes kept while running, and the running process's start time");
            var status = await CaptureStatus.Read(instance, jobs, default);
            var today = CaptureToday.Read(instance.Store, status, TimeZoneInfo.Utc);
            Check(status.Collectors.Single(c => c.Name == "browser") is { Health: "ok", Run: null } receiver &&
                receiver.BuildIdentity == status.BuildIdentity && today.BuildIdentity == status.BuildIdentity &&
                today.Collectors.Single(c => c.Name == "browser") is { Health: "ok", State: "waiting" },
                "a running browser receiver without a connection waits on the installed build");
            Check(before.SequenceEqual(Entries(locations.Agents)), "inspect leaves the agents directory intact");
            File.WriteAllText(Path.Combine(locations.Agents, instance.CaptureAgentLabel("broken") + ".plist"), "");
            try { await jobs.Inspect([], default); }
            catch (IOException error) when (error.Message.Contains("print failed")) { return; }
            throw new Exception("launchctl failure did not propagate");
        }
        finally { temp.Delete(recursive: true); }

        static void WriteExecutable(string path, string text)
        {
            File.WriteAllText(path, text);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        static string[] Entries(string path) => Directory.GetFileSystemEntries(path).Order(StringComparer.Ordinal).ToArray();
    }
}
