#:project ../Host/Cli/Orisumi.Cli.csproj
#:project ../Shared/Capture/Orisumi.Capture.csproj
#:property PublishAot=false
#:property AssemblyName=SchemaChecks

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Schemas;
using Orisumi.Cli;
using Orisumi.Core;

var root = Directory.GetParent(Path.GetDirectoryName(SourceFile())!)!.FullName;
var temporary = Directory.CreateTempSubdirectory("orisumi-schema-");
const string prefix = "Orisumi.Collectors.";
var projects = Directory.GetDirectories(Path.Combine(root, "Collectors"))
    .Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray();
var solution = XDocument.Load(Path.Combine(root, "Orisumi.slnx")).Descendants("Project")
    .Select(project => (string?)project.Attribute("Path")).ToArray();
var programs = await CollectorPrograms.Read(temporary.FullName, CancellationToken.None, Path.Combine(root, "Host/Cli/bin/Debug/net11.0"));
Check(programs.Length == projects.Count(project => Platforms.Runs(project.ToLowerInvariant(), Platforms.CurrentRid)),
    "build one executable per collector for this platform");
var expectedArguments = new Dictionary<string, string[]>
{
    ["antigravity"] = ["capture"],
    ["browser"] = ["capture"],
    ["claude"] = ["capture"],
    ["sync"] = ["capture"],
    ["codex"] = ["capture"],
    ["macos"] = ["foreground", "--windows", "--input", "--microphone", "--audio-output", "--camera"],
    ["vrchat"] = ["capture"],
    ["xiaomi"] = ["capture"],
    ["windows"] = ["foreground", "--windows", "--input", "--microphone", "--audio-output", "--camera"],
};
Check(!typeof(CollectorPrograms).Assembly.GetReferencedAssemblies().Any(reference => reference.Name!.StartsWith("orisumi-", StringComparison.Ordinal)),
    "host does not reference collectors");
Console.WriteLine("PASS: each collector has a standalone build and the host assembly has no collector reference");

try
{
    using (var writer = new SegmentStreamWriter(temporary.FullName, BilibiliSchema.Schema, "schema-check"))
    {
        writer.Stop();
        var check = SegmentChecker.Check(writer.CurrentPath);
        Check(check.Valid && check.Segment is { Category: "facts", Source: "bilibili" },
            $"bilibili segment: {string.Join(", ", check.Errors)}");
        using var db = Open(writer.CurrentPath);
        Check(Number(db, "SELECT count(*) FROM _kinds") == 14, "Bilibili fact kinds");
    }
    // Include streams written by another collector and streams without a collector (statements).
    foreach (var type in typeof(StreamSchema).Assembly.GetTypes())
        if (type.GetProperty("Schema", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is StreamSchema schema)
        {
            CheckDrift(schema);
            Check(DeclaredSchemas.For(schema.Category, schema.Source) == schema, $"{schema.Source} is registered for reading older segments");
        }
    CheckDrift(DesktopSchema.For("macos"));
    CheckDrift(DesktopSchema.For("windows"));
    var host = Path.Combine(root, "Host/Cli/bin/Debug/net11.0/orisumi.dll");
    var hostDescription = await ProgramDescription.Read(RunProcess.Dotnet, [host], default);
    Check(hostDescription is { Name: "host", Arguments: null }, "host describes only its name and version");
    await DescriptionShape(host, "name", "version");
    await InvalidDescription("""{"name":"host","version":"1","arguments":["capture"]}""");
    await InvalidDescription("""{"name":"browser","version":"1"}""");
    await InvalidDescription("""{"name":"browser","version":"1","arguments":[]}""");
    await InvalidDescription("""{"name":"browser","version":"1","arguments":["capture",null]}""");
    Console.WriteLine("PASS: host describe fields and invalid program descriptions");
    foreach (var project in projects)
    {
        var source = project;
        Check(solution.Count(path => path == $"Collectors/{project}/{prefix}{project}.csproj") == 1,
            project + " appears in Orisumi.slnx once");
        var name = source.ToLowerInvariant();
        {
            Check(!Directory.Exists(Path.Combine(root, "Collectors", project, "Schema")), project + " legacy schema directory");
            var (schema, count) = name switch
            {
                "antigravity" => (AntigravitySchema.Schema, 3),
                "claude" => (ClaudeSchema.Schema, 5),
                "codex" => (CodexSchema.Schema, 5),
                "vrchat" => (VRChatSchema.Schema, 3),
                "xiaomi" => (XiaomiSchema.Schema, 1),
                "sync" => (SyncSchema.Schema, 3),
                "browser" => (BrowserSchema.Schema, 8),
                _ => (DesktopSchema.For(name), 10),
            };
            Check(DriftSchemas.For(schema.Source) != null, $"missing drift policy for {name}");
            using var writer = new SegmentStreamWriter(temporary.FullName, schema, "schema-check");
            writer.Stop();
            var check = SegmentChecker.Check(writer.CurrentPath);
            Check(check.Valid && check.Segment is { Category: "facts" } segment && segment.Source == name &&
                segment.SchemaHash == schema.SchemaHash, $"{name} segment: {string.Join(", ", check.Errors)}");
            using var db = Open(writer.CurrentPath);
            Check(Number(db, "SELECT count(*) FROM _kinds") == count, name + " fact kinds");
        }
        if (!Platforms.Runs(name, Platforms.CurrentRid)) continue;
        var projectDirectory = Path.Combine(root, "Collectors", project) + Path.DirectorySeparatorChar;
        var program = programs.Single(program => program.Path.StartsWith(projectDirectory, StringComparison.Ordinal));
        Check(program.Description.Name == name && Path.GetFileName(program.Path) == $"orisumi-{name}.dll", project + " executable and describe name");
        if (expectedArguments.TryGetValue(name, out var arguments))
            Check(program.Description.Arguments!.SequenceEqual(arguments), project + " describe arguments");
        await DescriptionShape(program.Path, "arguments", "name", "version");
        var assembly = Assembly.LoadFrom(program.Path);
        Check(program.Description.Version == assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion &&
            System.Text.RegularExpressions.Regex.IsMatch(program.Description.Version, @"^0\.1\.0\+[0-9a-f]{40}$"),
            source + " describe reports the informational version with commit");
        Console.WriteLine($"PASS: describe {name} {program.Description.Version} [{string.Join(", ", program.Description.Arguments!)}]");
        Check(assembly.GetReferencedAssemblies().Any(reference => reference.Name == "ZstdSharp") == (source is "Antigravity" or "Claude" or "Codex" or "Sync"),
            source + " Zstandard assembly dependency");
    }
}
finally { temporary.Delete(recursive: true); }

static void CheckDrift(StreamSchema schema)
{
    var policy = DriftSchemas.For(schema.Source);
    Check(policy != null, $"missing drift policy for {schema.Source}");
    if (policy is not DriftPolicy.Declared declared)
    {
        Check(policy is DriftPolicy.BreakingOnly { Reason.Length: > 0 } or DriftPolicy.NotApplicable { Reason.Length: > 0 },
            $"missing drift rationale for {schema.Source}");
        return;
    }
    foreach (var v in declared.Variants)
        Check(v.Reason.Length > 0 && declared.Match(v.Path, v.Value) == v && !v.Read.Intersect(v.Ignored ?? []).Any(),
            $"invalid {schema.Source} declaration {v.Path}={v.Value}");
    foreach (var shared in declared.Variants.Where(v => !v.IsIgnored).GroupBy(v => v.ObjectPath))
        Check(shared.All(v => v.Read.SequenceEqual(shared.First().Read) && (v.Ignored ?? []).SequenceEqual(shared.First().Ignored ?? [])),
            $"inconsistent keys for {schema.Source} object {shared.Key}");
    foreach (var kind in declared.Kinds)
        Check(schema.Kinds.Any(k => k.Name == kind.Table && (kind.Column == null || k.Fields.Any(f => f.Name == kind.Column))),
            $"missing {schema.Source} silence target {kind.Table}.{kind.Column}");
}

static async Task DescriptionShape(string executable, params string[] fields)
{
    using var output = new StringWriter();
    Check(await RunProcess.Run(RunProcess.Dotnet, [executable, "describe"], output, default) == 0, "describe exits successfully");
    using var json = JsonDocument.Parse(output.ToString());
    Check(json.RootElement.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal).SequenceEqual(fields),
        executable + " describe JSON fields");
}

static async Task InvalidDescription(string json)
{
    try
    {
        await ProgramDescription.Read("fixture", [], default, (_, _, output, _) =>
        {
            output!.WriteLine(json);
            return Task.FromResult(0);
        });
    }
    catch (InvalidDataException) { return; }
    throw new Exception("accepted invalid describe payload " + json);
}

static string SourceFile([CallerFilePath] string path = "") => path;
static void Check(bool valid, string message) { if (!valid) throw new Exception(message); }
static SqliteConnection Open(string path)
{
    var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, Pooling = false }.ToString());
    db.Open();
    return db;
}
static long Number(SqliteConnection db, string sql)
{
    using var command = db.CreateCommand(); command.CommandText = sql; return (long)command.ExecuteScalar()!;
}
