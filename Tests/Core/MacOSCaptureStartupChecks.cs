using System.Diagnostics;
using System.Xml.Linq;
using Orisumi.Cli;
using Orisumi.Desktop;
using Orisumi.Core;

internal static class MacOSCaptureStartupChecks
{
    internal static async Task Run()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Console.WriteLine("Skipped: capture startup requires macOS.");
            return;
        }
        var dotnet = RunProcess.Dotnet;
        var host = Path.GetFullPath("Host/Cli/bin/Debug/net11.0/orisumi.dll");
        var temp = Directory.CreateTempSubdirectory("orisumi-startup-");
        try
        {
            await ConfigurationChecks();
        }
        finally { temp.Delete(recursive: true); }


        async Task ConfigurationChecks()
        {
            var instance = Instance.Create(Path.Combine(temp.FullName, "store & spaces ' 引号"), "test_startup");
            var store = instance.Store;
            var programs = Platforms.Collectors(Platforms.CurrentRid);
            foreach (var bundle in new[] { false, true })
            {
                if (bundle)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(store.HostExecutable)!);
                    File.WriteAllText(store.HostExecutable, "");
                }
                foreach (var name in programs)
                {
                    var launcher = HostBundle.CollectorLauncher(store.Host, instance.Name, name);
                    if (bundle) File.CreateHardLink(launcher, store.HostExecutable);
                    var label = instance.CaptureAgentLabel(name);
                    var path = Path.Combine(temp.FullName, name + ".plist");
                    MacCollectorJobs.LaunchAgent(instance, name, JobSpec.For(store, name, "fixture", bundle ? null : host)).Save(path);
                    var lint = await Process.RunAndCaptureTextAsync("/usr/bin/plutil", ["-lint", path], CancellationToken.None);
                    Check(lint.ExitStatus.ExitCode == 0, lint.StandardError);
                    var elements = XDocument.Load(path).Root!.Element("dict")!.Elements().ToArray();
                    var fields = Enumerable.Range(0, elements.Length / 2).ToDictionary(i => elements[i * 2].Value, i => elements[i * 2 + 1]);
                    string[] prefix = bundle ? [launcher] : [dotnet, host];
                    Check(fields["Label"].Value == label &&
                        fields["AssociatedBundleIdentifiers"].Elements().Select(item => item.Value).SequenceEqual([instance.BundleIdentifier]),
                        "collector uses its instance LaunchAgent label and is associated with Orisumi");
                    Check(fields["ProgramArguments"].Elements().Select(item => item.Value)
                        .SequenceEqual([.. prefix, "--store", store.Root, name, "capture"]), "argv boundaries survive XML encoding");
                    Check(fields["WorkingDirectory"].Value == store.Root, "collector starts in its store");
                    Check(fields["StandardOutPath"].Value == Path.Combine(store.Logs, name + ".out.log") &&
                        fields["StandardErrorPath"].Value == Path.Combine(store.Logs, name + ".err.log"), "per-source log paths");
                    Check(fields["RunAtLoad"].Name == "true" && fields["KeepAlive"].Name == "true" &&
                        fields["ThrottleInterval"].Value == "10" && fields["ExitTimeOut"].Value == "30", "launchd keeps collectors running");
                }
            }
            Console.WriteLine("PASS: all collector LaunchAgents preserve arguments with and without the bundle launcher");
        }
    }
}
