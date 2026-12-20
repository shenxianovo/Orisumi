using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Orisumi.Dev.Loc;

internal enum SourceRole { Production, Test, Tooling, Build, Documentation, Generated, Unclassified }

internal sealed record SourceFileMetric(string Path, string Language, SourceRole Role, int Lines, string? Module);

internal sealed partial record SourceSnapshot(IReadOnlyList<SourceFileMetric> Files)
{
    // The package's own name, the first `name:` in Package(name: ...).
    [GeneratedRegex(@"\bname:\s*""([^""]+)""")]
    private static partial Regex PackageName();

    public IReadOnlyList<string> UnclassifiedPaths => [.. Files
        .Where(file => file.Role == SourceRole.Unclassified)
        .Select(file => file.Path)
        .Order(StringComparer.Ordinal)];

    public static async Task<SourceSnapshot> ReadAsync(string root, CancellationToken token)
    {
        var paths = (await GitFiles(root, token))
            .Where(path => File.Exists(Path.Combine(root, path)))
            .Where(path => !File.GetAttributes(Path.Combine(root, path)).HasFlag(FileAttributes.ReparsePoint))
            .ToArray();
        var projects = paths.Where(path => path.EndsWith(".csproj", StringComparison.Ordinal)
                || Path.GetFileName(path) is "package.json" or "Package.swift")
            .Select(path => Project.Read(root, path))
            .OrderByDescending(project => project.Directory.Length)
            .ToArray();
        var files = new List<SourceFileMetric>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (SourceLanguages.Of(path) is not { } language) continue;
            var owner = projects.FirstOrDefault(project => path.StartsWith(project.Directory, StringComparison.Ordinal));
            var role = Role(path, language, owner);
            var text = await File.ReadAllTextAsync(Path.Combine(root, path), token);
            var (lines, references) = SourceLines.Analyze(text, language);
            var module = role switch
            {
                SourceRole.Test when references.Length > 0 => TestModule(path, references),
                SourceRole.Test when owner is { IsTest: true } => TestModule(owner.Manifest, owner.References),
                SourceRole.Test => owner?.Name ?? LocReport.CrossModule,
                SourceRole.Tooling => owner?.Name ?? "Scripts",
                _ => owner?.Name,
            };
            files.Add(new(path, language, role, lines, module));
        }
        return new(files);

        string TestModule(string source, IEnumerable<string> references)
        {
            var directory = Path.GetDirectoryName(Path.Combine(root, source))!;
            var targets = references.Select(reference => Path.GetFullPath(reference.Replace('\\', '/'), directory))
                .Select(full => Path.GetRelativePath(root, full).Replace('\\', '/').TrimEnd('/'))
                .ToHashSet(StringComparer.Ordinal);
            var referenced = projects.Where(project => !project.IsTest &&
                (targets.Contains(project.Manifest) || project.Manifest.EndsWith(".csproj", StringComparison.Ordinal)
                    && targets.Contains(project.Directory.TrimEnd('/')))).ToArray();
            return referenced is [var project] ? project.Name : LocReport.CrossModule;
        }
    }

    private static SourceRole Role(string path, string language, Project? owner) =>
        SourceLanguages.IsGenerated(path) ? SourceRole.Generated
        : language == "Markdown" ? SourceRole.Documentation
        : SourceLanguages.IsBuild(path, language) ? SourceRole.Build
        : owner is { IsTest: true } || SourceLanguages.IsTest(path) ? SourceRole.Test
        : path.StartsWith("tools/", StringComparison.Ordinal)
            || path.StartsWith("Tools/", StringComparison.Ordinal) ? SourceRole.Tooling
        : owner is null ? SourceRole.Unclassified : SourceRole.Production;

    private sealed record Project(string Name, string Manifest, bool IsTest, string[] References)
    {
        public string Directory { get; } = Path.GetDirectoryName(Manifest)!.Replace('\\', '/') is { Length: > 0 } directory
            ? directory + "/" : "";

        public static Project Read(string root, string path)
        {
            var full = Path.Combine(root, path);
            if (Path.GetFileName(path) == "Package.swift")
            {
                var name = PackageName().Match(File.ReadAllText(full)) is { Success: true } match ? match.Groups[1].Value : null;
                return new(name ?? new DirectoryInfo(Path.GetDirectoryName(full)!).Name, path, SourceLanguages.IsTest(path), []);
            }
            if (Path.GetFileName(path) == "package.json")
            {
                using var document = JsonDocument.Parse(File.ReadAllText(full));
                var name = document.RootElement.TryGetProperty("name", out var value) ? value.GetString() : null;
                return new(name ?? new DirectoryInfo(Path.GetDirectoryName(full)!).Name, path, SourceLanguages.IsTest(path), []);
            }
            XDocument project;
            try { project = XDocument.Load(full); }
            catch (System.Xml.XmlException error) { throw new InvalidDataException($"{path}: {error.Message}", error); }
            var references = project.Descendants().Where(element => element.Name.LocalName == "ProjectReference")
                .Select(element => element.Attribute("Include")?.Value).OfType<string>().ToArray();
            var isTest = SourceLanguages.IsTest(path) || project.Descendants().Any(element =>
                element.Name.LocalName == "IsTestProject" && element.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
            return new(Path.GetFileNameWithoutExtension(path), path, isTest, references);
        }
    }

    private static async Task<string[]> GitFiles(string root, CancellationToken token)
    {
        var git = await Process.RunAndCaptureTextAsync(new ProcessStartInfo("git",
            ["ls-files", "--cached", "--others", "--exclude-standard", "-z"])
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true,
        }, token);
        if (git.ExitStatus.Canceled) throw new OperationCanceledException(token);
        if (git.ExitStatus.ExitCode != 0) throw new IOException(git.StandardError.Trim());
        return git.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }
}
