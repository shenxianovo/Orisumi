#!/usr/bin/env dotnet
#:project ../Tools/Dev/Orisumi.Dev.csproj
#:include Fixtures/TemporaryGit.cs
#:property AssemblyName=LocChecks
#:property PublishAot=false
using System.Diagnostics;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Orisumi.Dev;
using Orisumi.Dev.Loc;

if (args.Length != 1)
    throw new ArgumentException("Provide the built orisumi-dev.dll path.");
var cli = Path.GetFullPath(args[0]);
var temp = Directory.CreateTempSubdirectory("orisumi-loc-");
try
{
    var root = temp.FullName;
    void Write(string path, string content)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
    Write("Orisumi.slnx", "<Solution />");
    Write("Host/Cli/Orisumi.Cli.csproj", "<Project />");
    Write(".gitignore", "ignored/\n");
    Write("Host/Cli/main.cs", "// comment\n\nConsole.WriteLine(1); // trailing comment\n");
    Write("Host/Cli/deleted.cs", "Console.WriteLine(0);\n");
    await Run("git", root, ["init", "-q"]);
    await Run("git", root, ["add", "."]);
    File.Delete(Path.Combine(root, "Host/Cli/deleted.cs"));
    Write("Host/Cli/main.cs", "// changed tracked file\nConsole.WriteLine(1);\nConsole.WriteLine(2);\n");
    Write("Tools/Dev/Orisumi.Dev.csproj", "<Project />");
    Write("Tools/Dev/dev.cs", "Console.WriteLine(3);\n");
    Write("Host/Cli/Extension/package.json", "{\"name\":\"extension\"}");
    Write("Host/Cli/Extension/main.ts", "/* comment */\nconst url = 'https://example.com/*literal*/';\n");
    Write("Host/Cli/Extension/test/main.test.mjs", "// test comment\ncheck();\n");
    Write("Host/Cli/Extension/package-lock.json", "{\n}\n");
    Write("Tests/Unit/Unit.csproj", "<Project><ItemGroup><ProjectReference Include=\"../../Host/Cli/Orisumi.Cli.csproj\" /></ItemGroup></Project>");
    Write("Tests/Unit/Check.cs", "check();\n");
    Write("Tests/loose.cs", "check();\n");
    Write("Tools/start.mjs", "// comment\nrun();\n");
    Write("Host/Cli/Schema/table.sql", "-- comment\n/* block */\nCREATE TABLE t(a TEXT);\n");
    Write("Host/Cli/App.xaml", "<!-- comment -->\n<Application />\n");
    Write("Host/App/Package.swift", "// swift-tools-version:6.0\nlet package = Package(name: \"OrisumiApp\", targets: [])\n");
    Write("Host/App/Sources/App/main.swift", "// comment\nprint(1)\n");
    Write("Host/App/Tests/AppTests/main.swift", "check()\n");
    Write("notes.md", "# Notes\n\ntext\n");
    Write("loose [file].ts", "const stray = 1;\n");
    Write("ignored/hidden.cs", "hidden();\n");
    Write("ignored/package.json", "{\"name\":\"hidden\"}");
    Write("photo.png", "not source");
    Directory.CreateDirectory(Path.Combine(root, "nested", "working directory"));
    var nested = Path.Combine(root, "nested", "working directory");
    var first = await Run("dotnet", nested, [cli, "dev", "loc", "--json"]);
    using (var json = JsonDocument.Parse(first))
    {
        var report = json.RootElement;
        Check(report.GetProperty("code").GetProperty("implementation").GetInt32() == 8, "implementation totals");
        Check(report.GetProperty("code").GetProperty("tests").GetInt32() == 4, "test totals");
        var modules = report.GetProperty("modules").EnumerateArray().ToDictionary(row => row.GetProperty("name").GetString()!);
        Check(modules["Orisumi.Cli"].GetProperty("implementation").GetInt32() == 4 && modules["Orisumi.Dev"].GetProperty("implementation").GetInt32() == 1, "tracked changes, SQL, XAML and Dev classification");
        Check(modules["OrisumiApp"].GetProperty("implementation").GetInt32() == 1 && modules["OrisumiApp"].GetProperty("tests").GetInt32() == 1,
            "a Swift package owns its sources and tests, and its manifest is build configuration");
        Check(modules["Orisumi.Cli"].GetProperty("tests").GetInt32() == 1, "test project reference");
        Check(modules["extension"].GetProperty("tests").GetInt32() == 1, "nearest nested project owns its tests");
        Check(modules["Cross-module"].GetProperty("tests").GetInt32() == 1, "standalone tests");
        Check(modules["Scripts"].GetProperty("implementation").GetInt32() == 1, "standalone scripts");
        Check(report.GetProperty("unclassifiedPaths").EnumerateArray().Select(path => path.GetString()).SequenceEqual(["loose [file].ts"]), "unclassified paths or ignored files");
        var roles = report.GetProperty("roles").EnumerateArray().ToDictionary(row => row.GetProperty("role").GetString()!);
        Check(roles["Documentation"].GetProperty("lines").GetInt32() == 2, "documentation outside code");
        Check(roles["Generated"].GetProperty("lines").GetInt32() == 2, "lockfiles outside code");
    }
    Console.WriteLine("PASS: worktree changes, untracked/ignored/deleted files, nested projects, roles and test ownership");

    var human = await Run("dotnet", nested, [cli, "dev", "loc"]);
    Check(human.StartsWith("Effective LOC · worktree · blank and comment-only lines excluded"), "legacy heading");
    Check(human.Contains("Outside code") && human.Contains("Module") && human.Contains("Language") && human.Contains("Impl") && human.Contains("Tests"), "legacy table sections");
    Check(human.Contains("█") && human.Contains("░") && human.Contains("loose [file].ts"), "bars or literal path escaping");
    Check(!human.Contains('\u001b') && !human.Split('\n').Any(line => line.EndsWith(' ')), "redirected output has control codes or trailing spaces");
    Console.WriteLine("PASS: legacy terminal layout, implementation/test bars and plain redirected output");

    Write("Tests/Single.cs", """"
        #!/usr/bin/env dotnet
        #:include Fixtures/*.cs
        /*
        #:project ../Tools/Dev/Orisumi.Dev.csproj
        */
        #:project ../Host/Cli/Orisumi.Cli.csproj
        var example = """
        #:project ../Tools/Dev/Orisumi.Dev.csproj
        """;
        """");
    Write("Tests/Multiple.cs", "#:project ../Host/Cli/Orisumi.Cli.csproj\n#:project ../Tools/Dev/Orisumi.Dev.csproj\ncheck();\n");
    using (var json = JsonDocument.Parse(await Run("dotnet", nested, [cli, "dev", "loc", "--json"])))
    {
        var report = json.RootElement;
        var tests = report.GetProperty("modules").EnumerateArray()
            .ToDictionary(row => row.GetProperty("name").GetString()!, row => row.GetProperty("tests").GetInt32());
        Check(report.GetProperty("code").GetProperty("tests").GetInt32() == 4 + 6 + 3, "count the lines after a file-based include glob");
        Check(tests["Orisumi.Cli"] == 7, $"expected the project test and 6 file-based lines, got {tests["Orisumi.Cli"]}");
        Check(tests["Cross-module"] == 4, "only loose and multi-project tests remain cross-module");
    }
    Console.WriteLine("PASS: file-based and project-based tests use the same ownership rules");

    Write("Host/Cli/strings.cs", "var text = \"\"\"\n// string content\n/* string content */\n\"\"\";\n");
    Write("Host/Cli/strings.swift", "let text = \"\"\"\n// string content\n/* string content */\n\"\"\"\n");
    Write("Host/Cli/Extension/strings.ts", "const text = `\n// string content\n/* string content */\n`;\n");
    using (var json = JsonDocument.Parse(await Run("dotnet", nested, [cli, "dev", "loc", "--json"])))
        Check(json.RootElement.GetProperty("code").GetProperty("implementation").GetInt32() == 20, "comment markers inside multiline strings must count as code");
    Console.WriteLine("PASS: C#, Swift and TypeScript multiline strings");

    Check(SourceLines.Analyze("#if false\n// comment\ncheck();\n#endif\n", "C#").Lines == 3,
        "count code but skip comment-only lines in inactive C# branches");

    var empty = Path.Combine(root, "empty");
    Directory.CreateDirectory(empty);
    await Run("git", empty, ["init", "-q"]);
    Write("empty/Orisumi.slnx", "<Solution />");
    Write("empty/Tools/Dev/Orisumi.Dev.csproj", "<Project />");
    var emptyText = await Run("dotnet", empty, [cli, "dev", "loc"]);
    Check(emptyText.Contains("Effective LOC") && emptyText.Contains("Total"), "empty code report");
    Console.WriteLine("PASS: checkout without code files");
}
finally
{
    TemporaryGit.Delete(temp);
}

// Compare the actual file-based checks with the SDK, independently of the LOC directive reader.
var checkout = Repository.Require();
var snapshot = await SourceSnapshot.ReadAsync(checkout, default);
var checks = snapshot.Files.Where(file => file.Path.StartsWith("Tests/", StringComparison.Ordinal)
    && file.Path.EndsWith("Checks.cs", StringComparison.Ordinal)).ToArray();
Check(checks.Length > 0, "no file-based checks found in the checkout");
await Parallel.ForEachAsync(checks, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (file, _) =>
{
    var itemJson = await Run("dotnet", checkout, ["build", file.Path, "--no-restore", "-getItem:ProjectReference"]);
    using var items = JsonDocument.Parse(itemJson);
    var references = items.RootElement.GetProperty("Items").GetProperty("ProjectReference").EnumerateArray()
        .Select(item => item.GetProperty("FullPath").GetString()!).Distinct().ToArray();
    var expected = references is [var project] ? Path.GetFileNameWithoutExtension(project) : "Cross-module";
    Check(file.Role == SourceRole.Test && file.Module == expected,
        $"{file.Path}: SDK references [{string.Join(", ", references)}] imply {expected}, LOC reported {file.Role} in {file.Module}");
});
Console.WriteLine($"PASS: LOC ownership agrees with the SDK for {checks.Length} file-based checks");

// Unit tests for the check-registration guard (positive and negative cases).
Check(CheckRegistrationErrors(
    ["Alpha", "Beta", "Gamma"],
    ["""
     class C {
         void M() {
             FileCheck("Alpha");
             CheckCommand.FileCheck("Beta", requiresBuild: true);
             RunFile("Gamma", "arg");
             // FileCheck("CommentedOut");
             var literal = "FileCheck(\"InString\")";
         }
     }
     """]).Length == 0, "valid check registrations should pass");
var missingReg = CheckRegistrationErrors(["Alpha", "Orphan"], ["""class C { void M() { FileCheck("Alpha"); } }"""]);
Check(missingReg.Any(error => error.Contains("Orphan", StringComparison.Ordinal)), "unregistered test file must fail");
var staleReg = CheckRegistrationErrors(["Alpha"], ["""class C { void M() { FileCheck("Alpha"); FileCheck("Deleted"); } }"""]);
Check(staleReg.Any(error => error.Contains("Deleted", StringComparison.Ordinal)), "stale check registration must fail");
var commentedOnly = CheckRegistrationErrors(["Commented"], ["""class C { void M() { /* FileCheck("Commented"); */ } }"""]);
Check(commentedOnly.Any(error => error.Contains("Commented", StringComparison.Ordinal)), "commented registration must not satisfy guard");

// Verify every Tests/*Checks.cs in the checkout is registered in CheckCommand or a DevPlatform.
var checkNames = checks.Select(file => Path.GetFileName(file.Path)[..^"Checks.cs".Length]);
var registrationFiles = new[]
{
    Path.Combine(checkout, "Tools/Dev/CheckCommand.cs"),
    Path.Combine(checkout, "Tools/Dev/Platforms/MacOS/DevPlatform.cs"),
    Path.Combine(checkout, "Tools/Dev/Platforms/Windows/DevPlatform.cs"),
}.Select(File.ReadAllText).ToArray();
var registrationErrors = CheckRegistrationErrors(checkNames, registrationFiles);
Check(registrationErrors.Length == 0, string.Join(Environment.NewLine, registrationErrors));
Console.WriteLine($"PASS: all {checks.Length} file-based checks are registered in CheckCommand or DevPlatform");

static string[] CheckRegistrationErrors(IEnumerable<string> testNames, IEnumerable<string> sources)
{
    var actual = testNames.ToHashSet(StringComparer.Ordinal);
    var registered = new HashSet<string>(StringComparer.Ordinal);
    foreach (var source in sources)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var method = call.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.Text,
                MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
                _ => null,
            };
            if (method is not ("FileCheck" or "RunFile")) continue;
            if (call.ArgumentList.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax literal &&
                literal.IsKind(SyntaxKind.StringLiteralExpression))
            {
                registered.Add(literal.Token.ValueText);
            }
        }
    }
    var errors = new List<string>();
    foreach (var name in actual.Except(registered).Order(StringComparer.Ordinal))
        errors.Add($"Tests/{name}Checks.cs is not registered in CheckCommand.cs or DevPlatform.cs");
    foreach (var name in registered.Except(actual).Order(StringComparer.Ordinal))
        errors.Add($"registered check '{name}' has no matching Tests/{name}Checks.cs");
    return [.. errors];
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static async Task<string> Run(string executable, string directory, string[] arguments)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var result = await Process.RunAndCaptureTextAsync(new ProcessStartInfo(executable, arguments)
    {
        WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true,
    }, timeout.Token);
    Check(result.ExitStatus is { ExitCode: 0, Canceled: false }, result.StandardError);
    return result.StandardOutput;
}
