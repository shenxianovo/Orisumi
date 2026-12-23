#:project ../Host/Cli/Orisumi.Cli.csproj
#:project ../Tools/Dev/Orisumi.Dev.csproj
#:property AssemblyName=InstanceChecks
#:property PublishAot=false

using System.Runtime.Versioning;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Orisumi.Cli;
using Orisumi.Cli.Capture;
using Orisumi.Dev;
using Orisumi.Desktop;
using Orisumi.Core;

[assembly: SupportedOSPlatform("macos")]

var checkout = Environment.CurrentDirectory;
var temp = Directory.CreateTempSubdirectory("orisumi-mac-instance-");
try
{
    Resolution();
    await Viz();
    await Install();
    await BuildBundle();
}
finally { temp.Delete(recursive: true); }

async Task Viz()
{
    var root = DirectoryPaths.Resolve(Directory.CreateDirectory(Under("site")).FullName);
    var site = new VizSite(root, Locations(root), "");
    File.WriteAllText(Path.Combine(root, "Orisumi.Viz"), "old");
    File.WriteAllText(Path.Combine(root, "viz.log"), "before");
    site.Require();
    void Stage(params string[] files)
    {
        Directory.CreateDirectory(Path.Combine(site.Staged, "wwwroot"));
        foreach (var file in files) File.WriteAllText(Path.Combine(site.Staged, file), "new");
    }
    string Live() => File.ReadAllText(Path.Combine(root, "Orisumi.Viz"));
    var restarts = new List<string>();
    Task Restart(CancellationToken token) { restarts.Add(Live()); return Task.CompletedTask; }

    Stage("Orisumi.Viz", "commands.json");
    await ExpectAsync<IOException>(() => site.Replace(Restart, _ => Task.CompletedTask, default), "index.html");
    Check(Live() == "old" && restarts.Count == 0, "an incomplete build never goes live");
    Stage("wwwroot/index.html");
    await ExpectAsync<IOException>(() => site.Replace(Restart, _ => throw new IOException("login failed"), default), "login failed");
    Check(Live() == "old" && restarts.SequenceEqual(["new", "old"]), "a failed check brings the old site back and starts it");
    Directory.Delete(site.Staged, recursive: true);
    Stage("Orisumi.Viz", "commands.json", "wwwroot/index.html");
    using (var log = File.AppendText(Path.Combine(root, "viz.log")))
    {
        await site.Replace(Restart, _ => Task.CompletedTask, default);
        log.Write(" after");
    }
    Check(!Directory.Exists(site.Staged), "the old site goes once the new one has passed");
    Check(Live() == "new" && File.ReadAllText(Path.Combine(root, "viz.log")) == "before after", "the log goes on across the exchange");

    const string help = "Usage:\n  orisumi raw values <table> [options]\n\nOptions:\n  --from <from>  start\n";
    Check(!PublishCommand.Missing(help, "raw values", ["table", "from"]).Any() &&
        PublishCommand.Missing(help, "raw values", ["ref", "until"]).SequenceEqual(["raw values ref", "raw values until"]) &&
        PublishCommand.Missing(help, "raw rows", ["table"]).SequenceEqual(["raw rows"]),
        "the released CLI lacks a command or an option that the site asks for");

    var probe = new Probe();
    using var client = new HttpClient(probe) { BaseAddress = new Uri("http://127.0.0.1/") };
    Task Verify() => VizSite.Check(client, new Uri("https://login.example.org"), default);
    await Verify();
    probe.Login = new Uri("https://other.example.org/");
    await ExpectAsync<IOException>(Verify, "跳转");
    probe.Api = HttpStatusCode.OK;
    await ExpectAsync<IOException>(Verify, "401");
    probe.Health = "bad";
    await ExpectAsync<IOException>(Verify, "健康");
}

void Resolution()
{
    var prod = Instance.Create(Under("prod"), "prod");
    var dev = Instance.Create(Under("dev"), "dev");
    Check(prod.CaptureAgentLabel("codex") == "dev.orisumi.prod.capture.codex" &&
        prod.BundleIdentifier == "dev.orisumi" && prod.CommandName == "orisumi", "prod names");
    Check(dev.CaptureAgentLabel("browser") == "dev.orisumi.dev.capture.browser" &&
        dev.AppAgentLabel == "dev.orisumi.dev.app" &&
        dev.BundleIdentifier == "dev.orisumi.canary" && dev.CommandName is null, "dev names");
    var other = Instance.Create(Under("other"), "test_codex");
    Check(other.CommandName is null && other.BundleIdentifier == dev.BundleIdentifier, "test instance names");
    Check(Instance.ProductionRoot().EndsWith("/Library/Application Support/Orisumi") &&
        Instance.DevelopmentRoot().EndsWith("/Library/Application Support/Orisumi-dev"), "default roots");
    Check(ChromeExtension.Id("/Users/quq/Orisumi/src/Collectors/Orisumi.Collectors.Browser/ChromeExtension") ==
        "jbdbjgpholjhaneogagghkkgbailcehi", "known Chrome extension ID vector");
    Console.WriteLine("PASS: macOS roots, bundle IDs, launchd labels and command links");
}

async Task Install()
{
    var fixture = Prepare("install system");
    var locations = Locations(fixture);
    var instance = Instance.Create(Under("install store '中文"), "dev");
    var store = instance.Store;
    using var output = new StringWriter();
    var first = Package("first", instance, null, ("host", 'a', "unused"), ("browser", 'b', "capture"), ("codex", 'c', "capture"));
    await Apply(first);
    Check(output.ToString().Contains("host: new dev+") && !Directory.Exists(locations.Commands) &&
        LaunchEvents().SequenceEqual(["bootstrap dev.orisumi.dev.app"]), "new host loads only the GUI when capture is stopped");
    var gui = Path.Combine(locations.Agents, instance.AppAgentLabel + ".plist");
    var fields = PlistFields(gui);
    Check(fields["RunAtLoad"].Name == "true" && fields["KeepAlive"].Name == "dict" && fields["SuccessfulExit"].Name == "false" &&
        fields["AssociatedBundleIdentifiers"].Elements().Single().Value == instance.BundleIdentifier &&
        fields["ProgramArguments"].Elements().Select(value => value.Value).SequenceEqual([HostBundle.AppExecutable(store.Host, "dev"), "--menu-bar"]),
        "dev GUI agent uses its signed bundle, starts at login and comes back after a crash but not after Quit");
    await CaptureStartup.Start(instance, new MacCollectorJobs(instance, locations), output, default);
    Check(output.ToString().Contains($"Started {instance.CaptureAgentLabel("browser")}") &&
        output.ToString().Contains($"Started {instance.CaptureAgentLabel("codex")}"), "start prints the native registration names");
    await Launchd.StopAgent(Agent("codex"), locations, default);
    ClearEvents();
    var sentinel = Path.Combine(store.Collector("browser"), "keep");
    File.WriteAllText(sentinel, "unchanged");
    var same = Package("same", instance, "v5.0.0", ("host", 'a', "unused"), ("browser", 'b', "capture"));
    output.GetStringBuilder().Clear();
    await Apply(same);
    Check(LaunchEvents().Length == 0 && File.Exists(sentinel) && output.ToString().Contains("browser: unchanged dev+") &&
        ReleaseManifest.Read(store.Manifest).Components.ContainsKey("codex"), "identical and omitted components keep their installed versions and processes");

    var changed = Package("collectors changed", instance, null, ("browser", 'd', "new-args"), ("codex", 'e', "new-stopped"));
    await Apply(changed);
    Check(!File.Exists(sentinel) && LaunchEvents().SequenceEqual(["bootout dev.orisumi.dev.capture.browser", "bootstrap dev.orisumi.dev.capture.browser"]) &&
        !File.Exists(Agent("codex")) && PlistFields(Agent("browser"))["ProgramArguments"].Elements().Last().Value == "new-args",
        "loaded replacements restart with the new describe arguments and stopped replacements stay stopped");

    ClearEvents();
    var newCollector = Package("another collector", instance, null, ("claude", 'f', "capture"));
    await Apply(newCollector);
    Check(LaunchEvents().SequenceEqual(["bootstrap dev.orisumi.dev.capture.claude"]), "a new collector starts while any collector is loaded");
    Check(Launcher("browser") == "Orisumi Dev browser" && Launcher("claude") == "orisumi",
        "each collector runs under its own name in System Settings, or under the CLI's when the installed host is older than the collector");
    ClearEvents();
    var newHost = Package("new host", instance, null, ("host", '1', "unused"));
    await Apply(newHost);
    Check(LaunchEvents().Take(2).SequenceEqual(Registered(instance.AppAgentLabel)) &&
        LaunchEvents().Skip(2).Chunk(2).OrderBy(pair => pair[0], StringComparer.Ordinal).SelectMany(pair => pair)
            .SequenceEqual([.. Registered(instance.CaptureAgentLabel("browser")), .. Registered(instance.CaptureAgentLabel("claude"))]) &&
        PlistFields(Agent("browser"))["ProgramArguments"].Elements().Last().Value == "new-args" && !File.Exists(Agent("codex")),
        "host replacement registers the GUI and every running collector again, since launchd pins login-loaded jobs to the old signature");
    Check(Launcher("claude") == "Orisumi Dev claude", "host replacement moves running collectors to the launchers of the new host");

    ClearEvents();
    await Apply(Package("host and collector", instance, null, ("host", '7', "unused"), ("claude", '8', "newer-args")));
    Check(LaunchEvents().Count(line => line == "bootstrap " + instance.CaptureAgentLabel("claude")) == 1 &&
        LaunchEvents().Count(line => line == "bootstrap " + instance.CaptureAgentLabel("browser")) == 1 &&
        PlistFields(Agent("claude"))["ProgramArguments"].Elements().Last().Value == "newer-args",
        "a collector replaced together with the host restarts once, with its new arguments");

    ClearEvents();
    var running = File.ReadAllText(store.Manifest);
    File.WriteAllText(Path.Combine(fixture, "killed-once"), instance.AppAgentLabel);
    await ExpectAsync<IOException>(() => Apply(Package("killed GUI", instance, null, ("host", '9', "unused"))), "OS_REASON_CODESIGNING");
    Check(File.ReadAllText(store.Manifest) == running && File.Exists(gui + ".loaded") && File.Exists(Agent("browser") + ".loaded") &&
        (await ProgramDescription.Read(store.HostExecutable, [], default, FixtureTools(fixture).Run)).Version == "dev+" + new string('7', 40),
        "a GUI that macOS kills at launch fails the installation and restores the previous host");

    foreach (var (release, programs) in new[]
    {
        ("killed collector after host", new[] { ("host", '9', "unused") }),
        ("killed replaced collector", [("browser", '9', "refused-args")]),
    })
    {
        File.WriteAllText(Path.Combine(fixture, "killed-once"), instance.CaptureAgentLabel("browser"));
        await ExpectAsync<IOException>(() => Apply(Package(release, instance, null, programs)), "OS_REASON_CODESIGNING");
        Check(File.ReadAllText(store.Manifest) == running && File.Exists(Agent("browser") + ".loaded") && File.Exists(Agent("claude") + ".loaded") &&
            PlistFields(Agent("browser"))["ProgramArguments"].Elements().Last().Value == "new-args",
            "a collector that macOS kills at launch fails the installation and restores the previous release");
    }

    File.WriteAllText(Path.Combine(fixture, "down"), instance.CaptureAgentLabel("browser"));
    await Apply(Package("host while a collector is down", instance, null, ("host", 'b', "unused")));
    Check(ReleaseManifest.Read(store.Manifest).Components["host"].Identity == new string('b', 40) && File.Exists(Agent("browser") + ".loaded"),
        "a collector that was already failing does not block an update");
    File.Delete(Path.Combine(fixture, "down"));
    await Apply(Package("host restored", instance, null, ("host", '7', "unused")));

    File.WriteAllText(Path.Combine(fixture, "killed-once"), instance.CaptureAgentLabel("claude"));
    await ExpectAsync<IOException>(() => CaptureStartup.Start(instance, new MacCollectorJobs(instance, locations), output, default), "OS_REASON_CODESIGNING");
    Check(!File.Exists(Agent("browser")) && !File.Exists(Agent("claude")), "capture start reports a collector that macOS kills and stops the others");
    await CaptureStartup.Start(instance, new MacCollectorJobs(instance, locations), output, default);
    await Launchd.StopAgent(Agent("codex"), locations, default);

    ClearEvents();
    var previous = File.ReadAllText(store.Manifest);
    var badHost = Package("bad combined release", instance, null, ("host", '2', "unused"), ("browser", '3', "capture"));
    var hostDirectory = ReleaseManifest.ComponentDirectory(badHost, "host");
    var info = Path.Combine(hostDirectory, HostBundle.Name, "Contents", "Info.plist");
    var original = File.ReadAllText(info);
    var releasePath = Path.Combine(badHost, ReleaseManifest.FileName);
    var manifest = ReleaseManifest.Read(releasePath);
    File.WriteAllText(info, original.Replace(instance.BundleIdentifier, "dev.orisumi"));
    RehashHost();
    await ExpectAsync<InvalidDataException>(() => Apply(badHost), "expected identifier");
    File.WriteAllText(info, original);
    File.WriteAllText(Path.Combine(hostDirectory, HostBundle.Name, "invalid-signature"), "");
    RehashHost();
    await ExpectAsync<InvalidDataException>(() => Apply(badHost), "strict signature verification failed");
    Check(File.ReadAllText(store.Manifest) == previous && LaunchEvents().Length == 0 &&
        (await ProgramDescription.Read(store.HostExecutable, [], default, FixtureTools(fixture).Run)).Version == "dev+" + new string('7', 40),
        "invalid releases leave the installed components intact");

    var failedStart = Package("failed start", instance, null, ("browser", '6', "capture"));
    File.WriteAllText(Path.Combine(fixture, "fail-once"), instance.CaptureAgentLabel("browser"));
    await ExpectAsync<IOException>(() => Apply(failedStart), "bootstrap");
    Check(File.ReadAllText(store.Manifest) == previous && File.Exists(Agent("browser") + ".loaded") &&
        PlistFields(Agent("browser"))["ProgramArguments"].Elements().Last().Value == "new-args", "failed restart rolls back files, manifest and the previous agent");
    await Apply(failedStart);
    Check(ReleaseManifest.Read(store.Manifest).Components["browser"].Identity == new string('6', 40), "rolled back release can be retried");

    await CaptureStartup.Stop(instance, new MacCollectorJobs(instance, locations), output, default);
    ClearEvents();
    var stopped = Package("added while stopped", instance, null, ("macos", '4', "capture"));
    await Apply(stopped);
    Check(LaunchEvents().Length == 0 && !File.Exists(Agent("macos")) && File.Exists(gui + ".loaded"), "adding to a stopped instance leaves capture stopped");

    var prod = Instance.Create(Under("temporary prod"), "prod");
    var prodRelease = Package("prod release", prod, "v5.0.0", ("host", '5', "unused"));
    await InstallCommand.Run(prod, prodRelease, new MacCollectorJobs(prod, locations), new MacInstallation(prod, locations, FixtureTools(fixture)), output, default);
    Check(new FileInfo(Path.Combine(locations.Commands, "orisumi")).LinkTarget == prod.Store.HostExecutable, "only prod installs the command link");
    var certificateFile = Path.Combine(fixture, "certificate.der");
    File.WriteAllText(certificateFile, "fixture certificate");
    await ExpectAsync<InvalidDataException>(() => new MacInstallation(prod, locations, FixtureTools(fixture))
        .VerifyHost(prod.Store.Host, true, default), "证书 SHA-256");
    await new MacInstallation(prod, locations, FixtureTools(fixture), ReleaseManifest.HashFile(certificateFile))
        .VerifyHost(prod.Store.Host, true, default);
    Console.WriteLine("PASS: launchd restarts and rollback, bundle signature, certificate and prod command link");

    Task Apply(string release) => InstallCommand.Run(instance, release, new MacCollectorJobs(instance, locations), new MacInstallation(instance, locations, FixtureTools(fixture)), output, default);
    string Agent(string name) => Launchd.CaptureAgentPlist(instance, locations, name);
    string[] LaunchEvents() => File.Exists(Path.Combine(fixture, "launch-events")) ? File.ReadAllLines(Path.Combine(fixture, "launch-events")) : [];
    string Launcher(string name) => Path.GetFileName(PlistFields(Agent(name))["ProgramArguments"].Elements().First().Value);
    string[] Registered(string label) => ["bootout " + label, "bootstrap " + label];
    void ClearEvents() => File.Delete(Path.Combine(fixture, "launch-events"));
    void RehashHost()
    {
        manifest.Components["host"] = manifest.Components["host"] with { Files = ReleaseManifest.HashFiles(hostDirectory) };
        manifest.Write(releasePath);
    }
}

async Task BuildBundle()
{
    var fixture = Prepare("bundle");
    File.WriteAllText(Path.Combine(fixture, "badge.c"), """
        #include <copyfile.h>
        #include <stddef.h>
        #include <string.h>
        int main(int argc, char **argv) {
            if (argc != 4 || strcmp(argv[1], "--badge-icon") != 0) return 2;
            return copyfile(argv[2], argv[3], NULL, COPYFILE_DATA) != 0;
        }
        """);
    await Repository.Query("/usr/bin/clang", fixture, default, ["badge.c", "-o", "badge"]);
    WriteExecutable(Path.Combine(fixture, "swift"), """
        #!/bin/sh
        set -eu
        [ "$1 $2 $3 $4 $5 $6 $7 $8" = 'build -c release --package-path Host/Platforms/MacOS/App --product OrisumiApp --scratch-path' ]
        if [ "${10}" = --show-bin-path ]; then printf '%s\n' "$9/release"; exit; fi
        [ "${10} ${11}" = '-Xswiftc -warnings-as-errors' ]
        /bin/mkdir -p "$9/release"
        /bin/cp "$(/usr/bin/dirname "$0")/badge" "$9/release/OrisumiApp"
        """);
    var instance = Instance.Create(Under("bundle instance"), "dev");
    var store = instance.Store;
    Directory.CreateDirectory(Path.GetDirectoryName(store.HostExecutable)!);
    File.Copy("/usr/bin/true", store.HostExecutable);
    var path = Environment.GetEnvironmentVariable("PATH");
    try
    {
        Environment.SetEnvironmentVariable("PATH", fixture + Path.PathSeparator + path);
        await new MacHostBuilder(FixtureTools(fixture)).Complete(checkout, store.Host, instance.Name, "1.0", "dev+fixture", default);
        var hostFields = PlistFields(Path.Combine(store.Host, HostBundle.Name, "Contents", "Info.plist"));
        Check(hostFields["CFBundleIdentifier"].Value == instance.BundleIdentifier &&
            hostFields["CFBundleExecutable"].Value == "Orisumi Dev menu bar" &&
            hostFields["CFBundleIconFile"].Value == "AppIcon.icns" && hostFields["LSUIElement"].Name == "true" &&
            hostFields["CFBundleVersion"].Value == "dev+fixture" &&
            hostFields["CFBundleName"].Value == "Orisumi Dev" && SystemName(Path.Combine(store.Host, HostBundle.Name)) == "Orisumi Dev.app" &&
            Repository.CollectorProjects(checkout, Platforms.CurrentRid).All(item => ReleaseManifest.HashFile(HostBundle.CollectorLauncher(store.Host, "dev", item.Component)) ==
                ReleaseManifest.HashFile(store.HostExecutable)) &&
            File.Exists(Path.Combine(store.Host, HostBundle.Name, "Contents", "Resources", "AppIcon.icns")) &&
            File.Exists(Path.Combine(store.Host, HostBundle.Name, "Contents", "Resources", "Mascot.png")), "deploy builds the dev app name, badged icon, menu bar mascot and a launcher for each collector");
    }
    finally { Environment.SetEnvironmentVariable("PATH", path); }
}

string Package(string directory, Instance instance, string? release, params (string Name, char Id, string Argument)[] programs)
{
    var path = Directory.CreateDirectory(Under(directory)).FullName;
    var components = new Dictionary<string, ReleaseComponent>(StringComparer.Ordinal);
    foreach (var (name, id, argument) in programs)
    {
        var component = ReleaseManifest.ComponentDirectory(path, name);
        var identity = new string(id, 40);
        var version = $"{release ?? "dev"}+{identity}";
        var description = JsonSerializer.Serialize(new ProgramDescription(name, version, name == "host" ? null : [argument]));
        var executable = name == "host" ? HostBundle.Executable(component) : Path.Combine(component, ProgramDescription.ExecutableName(name, Platforms.CurrentRid));
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        if (name == "host")
        {
            File.Copy("/usr/bin/true", executable);
            File.Copy("/usr/bin/true", HostBundle.AppExecutable(component, instance.Name));
            // The first host predates the claude collector.
            foreach (var source in id == 'a' ? ["browser", "codex"] : new[] { "browser", "claude", "codex" })
                File.Copy("/usr/bin/true", HostBundle.CollectorLauncher(component, instance.Name, source));
            var resources = Directory.CreateDirectory(Path.Combine(component, HostBundle.Name, "Contents", "Resources"));
            File.WriteAllText(Path.Combine(resources.FullName, "describe.json"), description);
            File.WriteAllText(Path.Combine(component, HostBundle.Name, "Contents", "Info.plist"), $$"""
                <plist version="1.0"><dict>
                <key>CFBundleIdentifier</key><string>{{instance.BundleIdentifier}}</string>
                <key>CFBundleExecutable</key><string>{{Path.GetFileName(HostBundle.AppExecutable(component, instance.Name))}}</string>
                </dict></plist>
                """);
        }
        else WriteExecutable(executable, $"#!/bin/sh\n[ \"$1\" = describe ] || exit 2\nprintf '%s\\n' {Quote(description)}\n");
        if (name == "browser")
        {
            var extension = Directory.CreateDirectory(Path.Combine(component, "extension"));
            File.WriteAllText(Path.Combine(extension.FullName, "manifest.json"), """{"name":"Browser"}""");
        }
        components.Add(name, new(identity, version, ReleaseManifest.HashFiles(component)));
    }
    new ReleaseManifest(release, instance.Name, Platforms.CurrentRid,
        new("0123456789abcdef0123456789abcdef01234567", checkout, "work", false), components)
        .Write(Path.Combine(path, ReleaseManifest.FileName));
    return path;
}

string Prepare(string name)
{
    var fixture = Directory.CreateDirectory(Under(name)).FullName;
    WriteExecutable(Path.Combine(fixture, "launchctl"), """
        #!/bin/sh
        set -eu
        root=$(/usr/bin/dirname "$0")
        case "$1" in
          print) [ -f "$root/agents/${2##*/}.plist.loaded" ] || exit 113
                 if [ -f "$root/down" ] && [ "$(/bin/cat "$root/down")" = "${2##*/}" ]; then
                   printf 'state = spawn scheduled\nlast exit code = 1\n'
                 elif [ -f "$root/killed-once" ] && [ "$(/bin/cat "$root/killed-once")" = "${2##*/}" ] && [ -f "$root/relaunched" ]; then
                   # launchd shows the process as running for a moment before macOS kills it.
                   if [ ! -f "$root/seen" ]; then /usr/bin/touch "$root/seen"; printf 'state = running\n'; exit; fi
                   /bin/rm "$root/killed-once" "$root/relaunched" "$root/seen"
                   printf 'state = not running\nlast exit reason = OS_REASON_CODESIGNING\n'
                 else printf 'state = running\n'; fi ;;
          bootout) /bin/rm "$root/agents/${2##*/}.plist.loaded"
                   printf 'bootout %s\n' "${2##*/}" >> "$root/launch-events" ;;
          bootstrap) label=${3##*/}
                     label=${label%.plist}
                     if [ -f "$root/fail-once" ] && [ "$(/bin/cat "$root/fail-once")" = "$label" ]; then /bin/rm "$root/fail-once"; exit 2; fi
                     /usr/bin/touch "$3.loaded"
                     if [ -f "$root/killed-once" ] && [ "$(/bin/cat "$root/killed-once")" = "$label" ]; then /usr/bin/touch "$root/relaunched"; fi
                     printf 'bootstrap %s\n' "$label" >> "$root/launch-events" ;;
          kickstart) printf 'kickstart %s\n' "${3##*/}" >> "$root/launch-events" ;;
          *) exit 2 ;;
        esac
        """);
    WriteExecutable(Path.Combine(fixture, "codesign"), """
        #!/bin/sh
        set -eu
        case "$1" in
          --force) [ "$2" = --sign ] && [ "$3" = 'Orisumi Development' ] && [ -e "$5" ] ;;
          --verify) [ -f "$3/Contents/Info.plist" ] && [ ! -e "$3/invalid-signature" ] ;;
          --display)
            case "$2" in
              --verbose=4) identifier=$(/usr/bin/plutil -extract CFBundleIdentifier raw "$3/Contents/Info.plist")
                           executable=$(/usr/bin/plutil -extract CFBundleExecutable raw "$3/Contents/Info.plist")
                           printf 'Executable=%s/Contents/MacOS/%s\nIdentifier=%s\nAuthority=Orisumi Development\n' "$3" "$executable" "$identifier" >&2 ;;
              --extract-certificates=*) /bin/cp "$(/usr/bin/dirname "$0")/certificate.der" "${2#*=}0" ;;
              *) exit 2 ;;
            esac ;;
          *) exit 2 ;;
        esac
        """);
    return fixture;
}

string Under(string path) => Path.Combine(temp.FullName, path);

static HostBundle.Tools FixtureTools(string root, CommandProcess? run = null) =>
    new(Path.Combine(root, "codesign"), run ?? ReadHostDescription);

static async Task<int> ReadHostDescription(string executable, string[] arguments, TextWriter? output, CancellationToken token)
{
    Check(arguments is ["describe"], "fixture host only handles describe");
    var resources = Path.Combine(Path.GetDirectoryName(executable)!, "..", "Resources");
    await output!.WriteAsync(await File.ReadAllTextAsync(Path.Combine(resources, "describe.json"), token));
    return 0;
}

static SystemLocations Locations(string root) => new(Path.Combine(root, "agents"), Path.Combine(root, "commands"), Path.Combine(root, "launchctl"));

static Dictionary<string, XElement> PlistFields(string path) => XDocument.Load(path).Descendants("key")
    .ToDictionary(key => key.Value, key => key.ElementsAfterSelf().First());

// The name Finder and System Settings show for a bundle.
string SystemName(string path) => Repository.Query("/usr/bin/osascript", checkout, default,
    ["-l", "JavaScript", "-e", "ObjC.unwrap($.NSFileManager.defaultManager.displayNameAtPath(" + JsonSerializer.Serialize(path) + "))"]).Result.Trim();

static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

static void WriteExecutable(string path, string text)
{
    File.WriteAllText(path, text);
    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
}

static async Task ExpectAsync<T>(Func<Task> action, string? message = null) where T : Exception
{
    try { await action(); }
    catch (T error) when (message is null || error.Message.Contains(message)) { return; }
    throw new Exception($"Expected {typeof(T).Name} ({message})");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

sealed class Probe : HttpMessageHandler
{
    internal HttpStatusCode Api = HttpStatusCode.Unauthorized;
    internal Uri Login = new("https://login.example.org/authorize");
    internal string Health = "ok";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/healthz" => new HttpResponseMessage { Content = new StringContent(Health) },
            "/api/overview" => new HttpResponseMessage(Api),
            "/" => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = Login } },
            _ => throw new Exception(request.RequestUri.ToString())
        });
}
