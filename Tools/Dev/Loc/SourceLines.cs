using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Orisumi.Dev.Loc;

internal static class SourceLanguages
{
    private static readonly IReadOnlyDictionary<string, string> Extensions =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".cs"] = "C#",
            [".css"] = "CSS",
            [".js"] = "JavaScript",
            [".jsx"] = "JavaScript",
            [".mjs"] = "JavaScript",
            [".cjs"] = "JavaScript",
            [".ts"] = "TypeScript",
            [".tsx"] = "TypeScript",
            [".mts"] = "TypeScript",
            [".cts"] = "TypeScript",
            [".swift"] = "Swift",
            [".sql"] = "SQL",
            [".xaml"] = "XAML",
            [".csproj"] = "MSBuild",
            [".props"] = "MSBuild",
            [".targets"] = "MSBuild",
            [".slnx"] = "XML",
            [".md"] = "Markdown",
            [".mdx"] = "Markdown",
            [".json"] = "JSON",
        };

    private static readonly string[] BuildLanguages = ["MSBuild", "XML", "JSON"];

    public static string? Of(string path) => Extensions.GetValueOrDefault(Path.GetExtension(path));

    public static bool IsBuild(string path, string language) =>
        BuildLanguages.Contains(language, StringComparer.Ordinal)
        || Path.GetFileName(path) is var name && (name == "Package.swift" || name.Contains(".config.", StringComparison.Ordinal));

    public static bool IsGenerated(string path) => Path.GetFileName(path).EndsWith("-lock.json", StringComparison.OrdinalIgnoreCase);

    public static bool IsTest(string path)
    {
        var segments = path.Split('/');
        if (segments[..^1].Any(segment => segment.Equals("tests", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("test", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("__tests__", StringComparison.OrdinalIgnoreCase)
            || segment.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        var parts = segments[^1].Split('.');
        return parts.Length > 2 && parts[1..^1].Any(part => part is "test" or "spec");
    }
}

internal static class SourceLines
{
    private static readonly IReadOnlyDictionary<string, string[]> LineComments =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["JavaScript"] = ["//"],
            ["SQL"] = ["--"],
            ["Swift"] = ["//"],
            ["TypeScript"] = ["//"],
        };

    private static readonly IReadOnlyDictionary<string, (string Start, string End)[]> BlockComments =
        new Dictionary<string, (string, string)[]>(StringComparer.Ordinal)
        {
            ["CSS"] = [("/*", "*/")],
            ["JavaScript"] = [("/*", "*/")],
            ["Swift"] = [("/*", "*/")],
            ["TypeScript"] = [("/*", "*/")],
            ["Markdown"] = [("<!--", "-->")],
            ["MSBuild"] = [("<!--", "-->")],
            ["SQL"] = [("/*", "*/")],
            ["XAML"] = [("<!--", "-->")],
            ["XML"] = [("<!--", "-->")],
        };

    public static (int Lines, string[] ProjectReferences) Analyze(string text, string language)
    {
        if (language == "C#") return AnalyzeCSharp(text);
        var lineTokens = LineComments.GetValueOrDefault(language) ?? [];
        var blockPairs = BlockComments.GetValueOrDefault(language) ?? [];
        string? activeBlockEnd = null;
        string? multilineEnd = null;
        var effectiveLines = 0;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
            if (LineHasCode(line, language, lineTokens, blockPairs, ref activeBlockEnd, ref multilineEnd))
                effectiveLines++;
        return (effectiveLines, []);
    }

    private static readonly CSharpParseOptions CSharpOptions = CSharpParseOptions.Default
        .WithDocumentationMode(DocumentationMode.None)
        .WithFeatures([new("FileBasedProgram", "true")]);

    private static (int Lines, string[] ProjectReferences) AnalyzeCSharp(string text)
    {
        var references = new List<string>();
        var code = text.ToCharArray();
        var inactiveLines = 0;
        var tokens = SyntaxFactory.ParseTokens(text, options: CSharpOptions);
        foreach (var trivia in tokens.SelectMany(token => token.LeadingTrivia.Concat(token.TrailingTrivia)))
        {
            if (trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia or SyntaxKind.DisabledTextTrivia)
            {
                // Roslyn leaves inactive branches unlexed. Count their code independently of the current platform.
                if (trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                    inactiveLines += AnalyzeCSharp(trivia.ToString()).Lines;
                code.AsSpan(trivia.SpanStart, trivia.Span.Length).Fill(' ');
            }
            else if (trivia.GetStructure() is IgnoredDirectiveTriviaSyntax { IsActive: true } directive &&
                directive.Content.ValueText.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries) is ["project", var path])
                references.Add(path.Trim().Trim('"'));
        }
        // Keep original line boundaries even when a block comment spans several lines.
        var lines = SourceText.From(text).Lines.Count(line => !code.AsSpan(line.Start, line.Span.Length).IsWhiteSpace());
        return (lines + inactiveLines, [.. references]);
    }

    private static bool LineHasCode(
        string line,
        string language,
        IReadOnlyList<string> lineTokens,
        IReadOnlyList<(string Start, string End)> blockPairs,
        ref string? activeBlockEnd,
        ref string? multilineEnd)
    {
        var position = 0;
        var hasCode = false;
        char? quote = null;
        var escaped = false;
        while (position < line.Length)
        {
            if (ConsumeActiveBlock(line, ref position, ref activeBlockEnd)) continue;
            if (activeBlockEnd is not null) break;
            if (ConsumeMultiline(line, ref position, ref multilineEnd, ref hasCode)) continue;
            if (quote is not null && ConsumeQuotedCharacter(line, ref position, ref quote, ref escaped, ref hasCode)) continue;
            if (StartsLineComment(line, position, lineTokens)) break;
            if (StartBlock(line, ref position, blockPairs, ref activeBlockEnd)) continue;
            if (StartMultiline(line, language, ref position, ref multilineEnd))
            {
                hasCode = true;
                continue;
            }
            if (ConsumeQuotedCharacter(line, ref position, ref quote, ref escaped, ref hasCode)) continue;
            if (!char.IsWhiteSpace(line[position])) hasCode = true;
            position++;
        }
        return hasCode;
    }

    private static bool StartMultiline(string line, string language, ref int position, ref string? end)
    {
        var rest = line.AsSpan(position);
        end = language switch
        {
            "JavaScript" or "TypeScript" when rest[0] == '`' => "`",
            "Swift" when rest.StartsWith("\"\"\"") => "\"\"\"",
            _ => null,
        };
        if (end is null) return false;
        position += end.Length;
        return true;
    }

    private static bool ConsumeMultiline(string line, ref int position, ref string? end, ref bool hasCode)
    {
        if (end is null) return false;
        hasCode |= !char.IsWhiteSpace(line[position]);
        if (line[position] == '\\')
            position = Math.Min(position + 2, line.Length);
        else if (line.AsSpan(position).StartsWith(end, StringComparison.Ordinal))
        {
            position += end.Length;
            end = null;
        }
        else position++;
        return true;
    }

    private static bool ConsumeActiveBlock(string line, ref int position, ref string? activeBlockEnd)
    {
        if (activeBlockEnd is null) return false;
        var end = line.IndexOf(activeBlockEnd, position, StringComparison.Ordinal);
        if (end < 0) return false;
        position = end + activeBlockEnd.Length;
        activeBlockEnd = null;
        return true;
    }

    private static bool ConsumeQuotedCharacter(
        string line,
        ref int position,
        ref char? quote,
        ref bool escaped,
        ref bool hasCode)
    {
        var character = line[position];
        if (quote is null)
        {
            if (character is not ('"' or '\'' or '`')) return false;
            quote = character;
            hasCode = true;
            position++;
            return true;
        }
        if (!char.IsWhiteSpace(character)) hasCode = true;
        if (escaped) escaped = false;
        else if (character == '\\') escaped = true;
        else if (character == quote) quote = null;
        position++;
        return true;
    }

    private static bool StartsLineComment(string line, int position, IReadOnlyList<string> tokens) =>
        tokens.Any(token => line.AsSpan(position).StartsWith(token, StringComparison.Ordinal));

    private static bool StartBlock(
        string line,
        ref int position,
        IReadOnlyList<(string Start, string End)> pairs,
        ref string? activeBlockEnd)
    {
        foreach (var pair in pairs)
        {
            if (!line.AsSpan(position).StartsWith(pair.Start, StringComparison.Ordinal)) continue;
            activeBlockEnd = pair.End;
            position += pair.Start.Length;
            return true;
        }
        return false;
    }
}
