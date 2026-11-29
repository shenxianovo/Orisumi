namespace Orisumi.Desktop;

internal static class WindowsPath
{
    internal static string? Append(string? path, string directory, Func<string, string> expand)
    {
        string Normalize(string entry) => expand(entry.Trim().Trim('"')).Trim('"').TrimEnd('\\', '/');

        var target = Normalize(directory);
        var existing = path ?? "";
        if (existing.Split(';').Any(entry => Normalize(entry).Equals(target, StringComparison.OrdinalIgnoreCase)))
            return null;

        var prefix = existing.TrimEnd(';');
        return prefix.Length == 0 ? directory : prefix + ";" + directory;
    }
}
