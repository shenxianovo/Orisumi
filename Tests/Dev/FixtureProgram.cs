using Orisumi.Core;

// Copy the SDK apphost with its managed payload so describe and publish cross a real process boundary.
internal static class FixtureProgram
{
    private const string ToolName = "Orisumi.Tests.Dev";
    private static string FileName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    internal static bool IsFixture => Path.GetFileName(Environment.ProcessPath) is { } name &&
        name != FileName("dotnet") && name != FileName(ToolName);

    internal static string Tool(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, ToolName + ".*"))
            if (Path.GetFileName(file) != FileName(ToolName))
                File.Copy(file, Path.Combine(directory, Path.GetFileName(file)), overwrite: true);
        var path = Path.Combine(directory, FileName(name));
        File.Copy(Path.Combine(AppContext.BaseDirectory, FileName(ToolName)), path);
        return path;
    }

    internal static void Describe(string executable, string identity)
    {
        var directory = Path.GetDirectoryName(executable)!;
        Tool(directory, Path.GetFileNameWithoutExtension(executable));
        using var output = File.CreateText(Path.Combine(directory, "describe.json"));
        new ProgramDescription("host", identity).Write(output);
    }
}
