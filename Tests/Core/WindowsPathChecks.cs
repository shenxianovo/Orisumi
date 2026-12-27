using Orisumi.Desktop;

internal static class WindowsPathChecks
{
    internal static void Run()
    {
        const string directory = @"C:\Users\Test\Orisumi\app\host";
        foreach (var (path, expected) in new (string?, string?)[]
        {
            (null, directory), ("", directory), (";;", directory),
            (directory, null), (directory.ToUpperInvariant(), null), (directory + @"\", null),
            ($"C:\\bin;\"{directory}\\\";;", null), (@"%USERPROFILE%\Orisumi\app\host", null),
            (@"%USERPROFILE%\bin;;", @"%USERPROFILE%\bin;" + directory),
        })
        {
            var actual = WindowsPath.Append(path, directory, value => value.Replace("%USERPROFILE%", @"C:\Users\Test"));
            if (actual != expected) throw new Exception($"Path [{path}] produced [{actual}], expected [{expected}]");
        }
        Console.WriteLine("PASS: Windows user Path appends once and preserves unexpanded entries");
    }
}
