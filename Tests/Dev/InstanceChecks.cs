using Orisumi.Dev;
using Orisumi.Core;

internal sealed partial class InstanceChecks(DirectoryInfo temp)
{
    private readonly string checkout = Environment.CurrentDirectory;

    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-instance-check-");
        try { await new InstanceChecks(temp).RunAll(); }
        finally { DeleteFixture(temp); }
    }

    private async Task RunAll()
    {
        Resolution();
        GitHubVersions();
        Changelog();
        ReleaseDecisions();
        TaskDefinition();
        await AppLogin();
        var source = Identity();
        await Task.WhenAll(source, Install(), RollbackChangedCollectors(), Update(), DeveloperCommands());
        // Only deployment and release change PATH, working directory and console.
        await Deployment(await source);
        Console.WriteLine("Instance, identity, install, deploy, release and update checks passed.");
    }

    private void Resolution()
    {
        var root = Directory.CreateDirectory(Under("checkout"));
        var output = root.CreateSubdirectory("src/project/bin");
        File.WriteAllText(Path.Combine(root.FullName, "Orisumi.slnx"), "<Solution />");
        Expect<DirectoryNotFoundException>(() => Instance.Resolve(output.FullName));
        var prod = Instance.Create(Under("outer"), "prod");
        var dev = Instance.Create(Path.Combine(prod.Store.Root, "nested"), "dev");
        var installed = Directory.CreateDirectory(Path.GetDirectoryName(dev.Store.HostExecutable)!);
        Check(Instance.Resolve(installed.FullName).Store.Root == dev.Store.Root, "nearest instance.json wins");
        var other = Instance.Create(Under("other"), "test_codex");
        Check(prod.BrowserPort == 47810 && dev.BrowserPort == 47811 && other.BrowserPort == 47913, "instance ports");
        Check(Path.GetFileName(Instance.ProductionRoot()) == "Orisumi" &&
            Path.GetFileName(Instance.DevelopmentRoot()) == "Orisumi-dev", "default instance roots");
        Expect<ArgumentException>(() => Instance.Create(Under("invalid"), "../prod"));
        var invalid = Directory.CreateDirectory(Under("invalid")).FullName;
        foreach (var json in new[] { """{"name":"prod","extra":1}""", """{"name":"prod","name":"dev"}""", """{"name":1}""" })
        {
            File.WriteAllText(Path.Combine(invalid, "instance.json"), json);
            Expect<InvalidDataException>(() => Instance.Open(invalid));
        }
        CheckCommand.Check[] sample = [new("Build", []), CheckCommand.Test("Schema"), new("AOT", [])];
        Check(CheckCommand.Select(sample, ["schema"]).Select(c => c.Name).SequenceEqual(["Build", "Schema"]) &&
            CheckCommand.Select(sample, ["build", "schema"]).Select(c => c.Name).SequenceEqual(["Build", "Schema"]) &&
            CheckCommand.Select(sample, ["aot"]).Select(c => c.Name).SequenceEqual(["AOT"]),
            "selecting a build-dependent check automatically prepends Build once");
        Check(ReleaseCommand.FormatUpdateCommand(new Version(6, 3, 0), "/tmp/a'b$c", "osx-arm64") == "orisumi update 6.3.0 --from '/tmp/a'\\''b$c'" &&
            ReleaseCommand.FormatUpdateCommand(new Version(6, 3, 0), @"E:\a'b$c", "win-x64") == @"orisumi update 6.3.0 --from 'E:\a''b$c'",
            "update command quotes special path characters literally per platform");
    }

    private string Package(string directory, Instance instance, string? release, char id)
    {
        var path = Directory.CreateDirectory(Under(directory)).FullName;
        var identity = new string(id, 40);
        FixtureProgram.Describe(Store.HostExecutableIn(Path.Combine(path, "host")), identity);
        var extension = Directory.CreateDirectory(ReleaseManifest.ExtensionDirectory(path));
        File.WriteAllText(Path.Combine(extension.FullName, "manifest.json"), """{"name":"Browser"}""");
        File.WriteAllText(Path.Combine(extension.FullName, "worker.js"), identity);
        new ReleaseManifest(release, instance.Name, Platforms.CurrentRid,
            new("0123456789abcdef0123456789abcdef01234567", "work", false), identity, ReleaseManifest.HashFiles(path)) { Channel = release is null ? "dev" : "local" }
            .Write(Path.Combine(path, ReleaseManifest.FileName));
        return path;
    }

    private string Under(string path) => Path.Combine(temp.FullName, path);

    private static void Expect<T>(Action action, string? message = null) where T : Exception
    {
        try { action(); }
        catch (T error) when (message is null || error.Message.Contains(message)) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    static async Task ExpectAsync<T>(Func<Task> action, string? message = null) where T : Exception
    {
        try { await action(); }
        catch (T error) when (message is null || error.Message.Contains(message)) { return; }
        throw new Exception($"Expected {typeof(T).Name} ({message})");
    }
}
