using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;

internal static class DocsContentChecks
{
    internal static void Run()
    {
        RunUnitTests();

        var root = Environment.CurrentDirectory;
        var factSources = typeof(StreamSchema).Assembly.GetTypes()
            .Select(type => type.GetProperty("Schema", BindingFlags.Public | BindingFlags.Static)?.GetValue(null))
            .OfType<StreamSchema>()
            .Append(DesktopSchema.For("macos"))
            .Append(DesktopSchema.For("windows"))
            .Where(schema => schema.Category == "facts")
            .Select(schema => schema.Source)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var errors = ValidateDocs(root, factSources);
        Check(errors.Length == 0, string.Join(Environment.NewLine, errors));
        Console.WriteLine($"PASS: docs meta.json, links, anchors, code paths and {factSources.Length} source pages are consistent");
    }

    static void RunUnitTests()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-docs-check-");
        try
        {
            var repo = temp.FullName;
            void Write(string rel, string content)
            {
                var full = Path.Combine(repo, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content);
            }

            // Valid baseline tree covering Chinese punctuation anchors, duplicate headings, fenced code blocks, and path exemptions.
            Write("Shared/Core/Real.cs", "// real file\n");
            Write("Docs/content/docs/meta.json", """{"title":"Test","pages":["overview","capture"]}""");
            Write("Docs/content/docs/overview/meta.json", """{"title":"Overview","root":true,"pages":["index"]}""");
            Write("Docs/content/docs/capture/meta.json", """{"title":"Capture","root":true,"pages":["index","---Sources---","sources/demo"]}""");
            Write("Docs/content/docs/overview/index.mdx", """
                ---
                title: Overview
                ---

                See [capture](../capture/index.mdx#未知空与未变要分开), [dup](../capture/index.mdx#节-1),
                [source](../capture/sources/demo.mdx), [external](https://example.com/x#nope),
                and `Shared/Core/Real.cs` or `Shared/Core/`.

                Exempt paths: `Shared/Core/<name>.cs`, `Shared/Core/*.cs`, `Host/Cli/bin/Debug/net11.0/orisumi.dll`,
                `Docs/out`, `Docs/out/index.html`, `Docs/content/docs/…`.

                ```md
                # Ignored Heading In Fence
                [broken](./does-not-exist.mdx) and `Shared/Core/MissingInFence.cs`
                ```

                Inline `[ignored](./does-not-exist.mdx)` inside backticks must not be treated as a link.
                """);
            Write("Docs/content/docs/capture/index.mdx", """
                ---
                title: Capture
                ---

                ## 未知、空与未变要分开

                ## 节

                ## 节
                """);
            Write("Docs/content/docs/capture/sources/demo.mdx", """
                ---
                title: Demo
                ---

                ## 概览
                """);

            var baseline = ValidateDocs(repo, ["demo"]);
            Check(baseline.Length == 0, $"valid fixture failed: {string.Join("; ", baseline)}");

            // Negative 1: unlisted orphan mdx
            Write("Docs/content/docs/overview/orphan.mdx", "---\ntitle: Orphan\n---\n");
            Check(ValidateDocs(repo, ["demo"]).Any(e => e.Contains("overview/orphan.mdx", StringComparison.Ordinal)),
                "unlisted mdx must fail");
            File.Delete(Path.Combine(repo, "Docs/content/docs/overview/orphan.mdx"));

            // Negative 2: meta.json points to missing page
            Write("Docs/content/docs/overview/meta.json", """{"title":"Overview","root":true,"pages":["index","ghost"]}""");
            Check(ValidateDocs(repo, ["demo"]).Any(e => e.Contains("overview/ghost.mdx", StringComparison.Ordinal)),
                "missing meta.json page must fail");
            Write("Docs/content/docs/overview/meta.json", """{"title":"Overview","root":true,"pages":["index"]}""");

            // Negative 3: broken relative link, broken anchor, and broken backtick code path
            var saved = File.ReadAllText(Path.Combine(repo, "Docs/content/docs/overview/index.mdx"));
            Write("Docs/content/docs/overview/index.mdx", saved + "\n[bad link](./missing.mdx) [bad anchor](../capture/index.mdx#不存在) `Shared/Core/Missing.cs` `Docs/outdated`\n");
            var broken = ValidateDocs(repo, ["demo"]);
            Check(broken.Any(e => e.Contains("./missing.mdx", StringComparison.Ordinal)), "broken relative link must fail");
            Check(broken.Any(e => e.Contains("#不存在", StringComparison.Ordinal)), "broken anchor must fail");
            Check(broken.Any(e => e.Contains("Shared/Core/Missing.cs", StringComparison.Ordinal)), "missing repo path must fail");
            Check(broken.Any(e => e.Contains("Docs/outdated", StringComparison.Ordinal)), "only the generated docs directory is exempt");
            Write("Docs/content/docs/overview/index.mdx", saved);

            // Negative 4: missing source doc and orphan source doc
            Check(ValidateDocs(repo, ["demo", "missing_source"]).Any(e => e.Contains("capture/sources/missing_source.mdx", StringComparison.Ordinal)),
                "missing source page must fail");
            Check(ValidateDocs(repo, []).Any(e => e.Contains("capture/sources/demo.mdx", StringComparison.Ordinal)),
                "orphan source page must fail");

            Console.WriteLine("PASS: docs content guard positive and negative unit tests");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    static string[] ValidateDocs(string repoRoot, IReadOnlyCollection<string> declaredFactSources)
    {
        var errors = new List<string>();
        var docsRoot = Path.Combine(repoRoot, "Docs", "content", "docs");
        if (!Directory.Exists(docsRoot))
            return [$"missing docs root: {docsRoot}"];

        var mdxFiles = Directory.EnumerateFiles(docsRoot, "*.mdx", SearchOption.AllDirectories)
            .Select(path => NormalizeRel(Path.GetRelativePath(docsRoot, path)))
            .ToHashSet(StringComparer.Ordinal);

        // 1. Validate meta.json coverage
        var rootMetaPath = Path.Combine(docsRoot, "meta.json");
        if (!File.Exists(rootMetaPath))
        {
            errors.Add("missing Docs/content/docs/meta.json");
        }
        else
        {
            var listed = new HashSet<string>(StringComparer.Ordinal);
            using var rootDoc = JsonDocument.Parse(File.ReadAllText(rootMetaPath));
            foreach (var section in rootDoc.RootElement.GetProperty("pages").EnumerateArray())
            {
                var dir = section.GetString()!;
                var sectionMetaPath = Path.Combine(docsRoot, dir, "meta.json");
                if (!File.Exists(sectionMetaPath))
                {
                    errors.Add($"missing section meta.json: Docs/content/docs/{dir}/meta.json");
                    continue;
                }
                using var sectionDoc = JsonDocument.Parse(File.ReadAllText(sectionMetaPath));
                foreach (var entry in sectionDoc.RootElement.GetProperty("pages").EnumerateArray())
                {
                    var page = entry.GetString()!;
                    if (page.StartsWith("---", StringComparison.Ordinal)) continue;
                    var rel = NormalizeRel(Path.Combine(dir, page + ".mdx"));
                    listed.Add(rel);
                    if (!mdxFiles.Contains(rel))
                        errors.Add($"meta.json references missing page: {rel}");
                }
            }
            foreach (var orphan in mdxFiles.Except(listed).Order(StringComparer.Ordinal))
                errors.Add($"mdx page not listed in meta.json: {orphan}");
        }

        // 2. Collect headings per file (skipping fenced code blocks)
        var headings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var fileLines = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var rel in mdxFiles)
        {
            var lines = File.ReadAllLines(Path.Combine(docsRoot, rel));
            fileLines[rel] = lines;
            headings[rel] = ExtractHeadingSlugs(lines);
        }

        // 3. Validate links, anchors, and backticked repository paths
        string[] repoRoots = ["Host/", "Shared/", "Collectors/", "Tests/", "Tools/", "Docs/", "Viz/", "Assets/"];
        var linkRegex = new Regex(@"(?<!!)\[[^\]]+\]\(([^)\s]+)\)", RegexOptions.Compiled);
        var codeSpanRegex = new Regex(@"`([^`\r\n]+)`", RegexOptions.Compiled);

        foreach (var rel in mdxFiles.Order(StringComparer.Ordinal))
        {
            var dir = Path.GetDirectoryName(rel) ?? "";
            var inFence = false;
            var fenceChar = '\0';
            var lineNumber = 0;
            foreach (var rawLine in fileLines[rel])
            {
                lineNumber++;
                var trimmed = rawLine.TrimStart();
                if (IsFenceLine(trimmed, ref inFence, ref fenceChar)) continue;
                if (inFence) continue;

                // Check backticked repository paths first
                foreach (Match m in codeSpanRegex.Matches(rawLine))
                {
                    var token = m.Groups[1].Value.Trim();
                    if (!repoRoots.Any(prefix => token.StartsWith(prefix, StringComparison.Ordinal))) continue;
                    if (IsExemptPath(token)) continue;
                    var trimmedPath = token.TrimEnd('/');
                    var full = Path.Combine(repoRoot, trimmedPath);
                    if (!File.Exists(full) && !Directory.Exists(full))
                        errors.Add($"{rel}:{lineNumber}: missing repository path `{token}`");
                }

                // Strip inline code spans before scanning markdown links
                var withoutCode = codeSpanRegex.Replace(rawLine, "");
                foreach (Match m in linkRegex.Matches(withoutCode))
                {
                    var target = m.Groups[1].Value;
                    if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                        target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string targetRel;
                    string? anchor = null;
                    if (target.StartsWith('#'))
                    {
                        targetRel = rel;
                        anchor = Uri.UnescapeDataString(target[1..]);
                    }
                    else
                    {
                        var hash = target.IndexOf('#');
                        var pathPart = hash >= 0 ? target[..hash] : target;
                        anchor = hash >= 0 ? Uri.UnescapeDataString(target[(hash + 1)..]) : null;
                        if (pathPart.StartsWith('/')) continue;
                        targetRel = NormalizeRel(Path.GetRelativePath(docsRoot, Path.GetFullPath(Path.Combine(docsRoot, dir, pathPart))));
                        if (!mdxFiles.Contains(targetRel))
                        {
                            errors.Add($"{rel}:{lineNumber}: broken relative link ({target})");
                            continue;
                        }
                    }
                    if (!string.IsNullOrEmpty(anchor) && !headings[targetRel].Contains(anchor))
                        errors.Add($"{rel}:{lineNumber}: broken anchor ({target}) in {targetRel}");
                }
            }
        }

        // 4. Validate facts sources <-> capture/sources/<source>.mdx
        var expectedSources = declaredFactSources.ToHashSet(StringComparer.Ordinal);
        var actualSources = mdxFiles
            .Where(rel => rel.StartsWith("capture/sources/", StringComparison.Ordinal) && rel.EndsWith(".mdx", StringComparison.Ordinal))
            .Select(rel => Path.GetFileNameWithoutExtension(rel))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var missing in expectedSources.Except(actualSources).Order(StringComparer.Ordinal))
            errors.Add($"missing source documentation: capture/sources/{missing}.mdx");
        foreach (var extra in actualSources.Except(expectedSources).Order(StringComparer.Ordinal))
            errors.Add($"source documentation has no declared facts schema: capture/sources/{extra}.mdx");

        return [.. errors];
    }

    static bool IsExemptPath(string token) =>
        token.Contains('*') || token.Contains('<') || token.Contains('>') ||
        token.Contains('…') || token.Contains("...", StringComparison.Ordinal) ||
        token.Contains(' ') || token.Contains("/bin/", StringComparison.Ordinal) ||
        token.Contains("/obj/", StringComparison.Ordinal) || token.StartsWith("bin/", StringComparison.Ordinal) ||
        token == "Docs/out" || token.StartsWith("Docs/out/", StringComparison.Ordinal);

    static bool IsFenceLine(string trimmed, ref bool inFence, ref char fenceChar)
    {
        if (!inFence)
        {
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = true;
                fenceChar = '`';
                return true;
            }
            if (trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = true;
                fenceChar = '~';
                return true;
            }
            return false;
        }
        if ((fenceChar == '`' && trimmed.StartsWith("```", StringComparison.Ordinal)) ||
            (fenceChar == '~' && trimmed.StartsWith("~~~", StringComparison.Ordinal)))
        {
            inFence = false;
            return true;
        }
        return false;
    }

    static HashSet<string> ExtractHeadingSlugs(string[] lines)
    {
        var slugs = new HashSet<string>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var inFence = false;
        var fenceChar = '\0';
        var headingRegex = new Regex(@"^#{1,6}\s+(.+?)\s*$", RegexOptions.Compiled);
        var mdLinkRegex = new Regex(@"\[([^\]]+)\]\([^)]+\)", RegexOptions.Compiled);

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.TrimStart();
            if (IsFenceLine(trimmed, ref inFence, ref fenceChar)) continue;
            if (inFence) continue;
            var m = headingRegex.Match(rawLine);
            if (!m.Success) continue;
            var text = mdLinkRegex.Replace(m.Groups[1].Value, "$1").Replace("`", "");
            var baseSlug = Slugify(text);
            if (baseSlug.Length == 0) continue;
            if (!counts.TryGetValue(baseSlug, out var seen))
            {
                counts[baseSlug] = 1;
                slugs.Add(baseSlug);
            }
            else
            {
                counts[baseSlug] = seen + 1;
                slugs.Add($"{baseSlug}-{seen}");
            }
        }
        return slugs;
    }

    static string Slugify(string heading)
    {
        var sb = new StringBuilder(heading.Length);
        var pendingDash = false;
        foreach (var ch in heading.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                if (pendingDash && sb.Length > 0) sb.Append('-');
                pendingDash = false;
                sb.Append(ch);
            }
            else if (ch == '-' || char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) pendingDash = true;
            }
        }
        return sb.ToString();
    }

    static string NormalizeRel(string path) => path.Replace('\\', '/');
}
