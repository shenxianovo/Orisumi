using System.Text.RegularExpressions;
using Orisumi.Core;

namespace Orisumi.Dev;

internal sealed record ChangelogEntry(Version Version, string? Date, string Notes);

internal static partial class ReleaseChangelog
{
    internal const string FileName = "CHANGELOG.md";

    internal static IReadOnlyList<ChangelogEntry> Read(string checkout)
    {
        var path = Path.Combine(checkout, FileName);
        if (!File.Exists(path)) throw new InvalidDataException($"仓库根目录缺少 {FileName}。");
        return Parse(File.ReadAllText(path));
    }

    internal static IReadOnlyList<ChangelogEntry> Parse(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var raw = new List<(Version Version, string? Date, List<string> Lines)>();
        var seen = new HashSet<Version>();

        var sawUnreleased = false;
        List<string>? current = null;
        char? fenceChar = null;
        var fenceLength = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var lineNumber = i + 1;

            var fence = FencePattern().Match(line);
            if (fence.Success)
            {
                var marker = fence.Groups[1].Value;
                if (fenceChar is null)
                {
                    fenceChar = marker[0];
                    fenceLength = marker.Length;
                }
                else if (marker[0] == fenceChar && marker.Length >= fenceLength && line.Trim() == marker)
                {
                    fenceChar = null;
                    fenceLength = 0;
                }
                current?.Add(line);
                continue;
            }

            if (fenceChar is null && line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (UnreleasedPattern().IsMatch(line))
                {
                    if (sawUnreleased)
                        throw new InvalidDataException($"{FileName} 第 {lineNumber} 行存在重复的 [Unreleased] 标题。");
                    if (raw.Count > 0)
                        throw new InvalidDataException($"{FileName} 第 {lineNumber} 行的 [Unreleased] 标题必须位于已发布版本之前。");
                    sawUnreleased = true;
                    current = null;
                    continue;
                }

                var heading = VersionHeadingPattern().Match(line);
                var version = heading.Success ? ReleaseVersion.Parse(heading.Groups[1].Value) : null;
                if (!heading.Success || version is null)
                    throw new InvalidDataException(
                        $"{FileName} 第 {lineNumber} 行标题格式无效：\"{line}\"。请使用 \"## [X.Y.Z]\" 或 \"## [X.Y.Z] - YYYY-MM-DD\"。");
                if (!seen.Add(version))
                    throw new InvalidDataException($"{FileName} 第 {lineNumber} 行存在重复的版本 {version}。");

                var date = heading.Groups[2].Success ? heading.Groups[2].Value : null;
                current = [];
                raw.Add((version, date, current));
                continue;
            }

            current?.Add(line);
        }

        var entries = new List<ChangelogEntry>(raw.Count);
        foreach (var item in raw)
        {
            var notes = TrimReleaseBody(item.Lines);
            if (notes.Length == 0)
                throw new InvalidDataException($"{FileName} 中版本 {item.Version} 的变更说明为空。");
            entries.Add(new ChangelogEntry(item.Version, item.Date, notes));
        }
        return entries;
    }

    internal static ChangelogEntry Resolve(IReadOnlyList<ChangelogEntry> entries, string? requested)
    {
        if (entries.Count == 0)
            throw new InvalidDataException($"{FileName} 中没有可发布的版本节。");
        if (requested is null) return entries[0];

        var version = ReleaseVersion.Require(requested);
        return entries.FirstOrDefault(entry => entry.Version == version) ??
            throw new InvalidDataException($"{FileName} 中没有版本 {version} 的记录。");
    }

    private static string TrimReleaseBody(List<string> lines)
    {
        var start = 0;
        var end = lines.Count;
        while (end > start && string.IsNullOrWhiteSpace(lines[end - 1])) end--;

        var refEnd = end;
        while (refEnd > start && LinkReferencePattern().IsMatch(lines[refEnd - 1].Trim())) refEnd--;
        if (refEnd < end)
        {
            end = refEnd;
            while (end > start && string.IsNullOrWhiteSpace(lines[end - 1])) end--;
        }

        while (start < end && string.IsNullOrWhiteSpace(lines[start])) start++;
        return string.Join('\n', lines.GetRange(start, end - start));
    }

    [GeneratedRegex(@"^## \[(\d+\.\d+\.\d+)\](?:\s+-\s+(\d{4}-\d{2}-\d{2}))?\s*$")]
    private static partial Regex VersionHeadingPattern();

    [GeneratedRegex(@"^## \[Unreleased\]\s*$")]
    private static partial Regex UnreleasedPattern();

    [GeneratedRegex(@"^ {0,3}(`{3,}|~{3,})")]
    private static partial Regex FencePattern();

    [GeneratedRegex(@"^\[[^\]]+\]:\s+\S+")]
    private static partial Regex LinkReferencePattern();
}
