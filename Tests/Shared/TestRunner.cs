global using static TestRunner;

internal static class TestRunner
{
    internal static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    // Git objects and superseded segments (including .sqlite.<time>.<n>) can be read-only.
    internal static void DeleteFixture(DirectoryInfo root)
    {
        if (OperatingSystem.IsWindows())
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in root.EnumerateFiles("*", options))
                if (file.IsReadOnly) file.IsReadOnly = false;
        }
        root.Delete(recursive: true);
    }

    internal static Func<string[], Task> Sync(Action run) => _ =>
    {
        run();
        return Task.CompletedTask;
    };

    internal static Task Dispatch(string[] args, Dictionary<string, Func<string[], Task>> checks)
    {
        if (args is ["--verify", .. var expected])
        {
            Check(expected.Order().SequenceEqual(checks.Keys.Order()),
                $"CheckCommand [{string.Join(", ", expected)}] differs from tests [{string.Join(", ", checks.Keys)}]");
            return Task.CompletedTask;
        }
        if (args is not [var name, .. var rest] || !checks.TryGetValue(name, out var run))
            throw new ArgumentException($"Expected one of {string.Join(", ", checks.Keys)}");
        return run(rest);
    }
}
