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
    ["valorant"] = ["capture"],
    ["xiaomi"] = ["capture"],
    ["windows"] = ["foreground", "--windows", "--input", "--microphone", "--audio-output", "--camera"],
};
Check(!typeof(CollectorPrograms).Assembly.GetReferencedAssemblies().Any(reference => reference.Name!.StartsWith("orisumi-", StringComparison.Ordinal)),
    "host does not reference collectors");
Console.WriteLine("PASS: each collector has a standalone build and the host assembly has no collector reference");

try
{
    var expectedKinds = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["android"] = 5,
        ["antigravity"] = 3,
        ["bilibili"] = 14,
        ["browser"] = 9,
        ["chatgpt"] = 2,
        ["claude"] = 5,
        ["codex"] = 5,
        ["macos"] = 10,
        ["statements"] = 1,
        ["sync"] = 3,
        ["valorant"] = 2,
        ["vrchat"] = 3,
        ["windows"] = 10,
        ["x"] = 14,
        ["xiaomi"] = 1,
    };
    // Include streams written by another collector and streams without a collector (statements).
    var schemas = typeof(StreamSchema).Assembly.GetTypes()
        .Select(type => type.GetProperty("Schema", BindingFlags.Public | BindingFlags.Static)?.GetValue(null))
        .OfType<StreamSchema>()
        .Append(DesktopSchema.For("macos"))
        .Append(DesktopSchema.For("windows"))
        .OrderBy(schema => schema.Category, StringComparer.Ordinal)
        .ThenBy(schema => schema.Source, StringComparer.Ordinal)
        .ToArray();
    Check(schemas.Length == expectedKinds.Count,
        $"declared schemas ({schemas.Length}) do not match expectedKinds ({expectedKinds.Count})");
    foreach (var schema in schemas)
    {
        CheckDrift(schema);
        var registered = DeclaredSchemas.For(schema.Category, schema.Source);
        Check(registered != null && registered.SchemaHash == schema.SchemaHash, $"{schema.Source} is registered for reading older segments");
        Check(expectedKinds.TryGetValue(schema.Source, out var count), $"unexpected schema {schema.Source}");
        using var writer = new SegmentStreamWriter(temporary.FullName, schema, "schema-check");
        writer.Stop();
        var check = SegmentChecker.Check(writer.CurrentPath);
        Check(check.Valid && check.Segment is { } segment && segment.Category == schema.Category &&
            segment.Source == schema.Source && segment.SchemaHash == schema.SchemaHash,
            $"{schema.Category}/{schema.Source} segment: {string.Join(", ", check.Errors)}");
        using var db = Open(writer.CurrentPath);
        foreach (var table in SegmentSchema.Tables)
            foreach (var column in SegmentDb.Columns(db, table).Keys)
                Check(SegmentDescriptions.Column(table, column).Length > 0, $"missing description for {table}.{column}");
        Check(Number(db, "SELECT count(*) FROM _kinds") == count, $"{schema.Source} kinds");
        foreach (var kind in schema.Kinds)
        {
            var expectedScope = schema.Source switch
            {
                "browser" => "profile",
                "chatgpt" => "global",
                "x" when kind.Name is "tweet" or "user" or "post_metrics" => "global",
                "bilibili" when kind.Name is "media" or "part" or "user" or "comment" => "global",
                "x" or "bilibili" or "xiaomi" => "account",
                _ => "device"
            };
            var observation = kind.Shape == KindShape.Event ? "event" :
                schema.Source is "x" or "bilibili" or "chatgpt" || kind.Name is "app" or "thread" or "conversation" or "page"
                ? "sampled" : "continuous";
            Check(Number(db, $"SELECT count(*) FROM _kinds WHERE name='{kind.Name}' AND observation='{observation}' AND identity_scope='{expectedScope}'") == 1,
                $"{schema.Source}.{kind.Name} observation and identity scope");
        }
        if (schema.Source == "browser")
            Check(Number(db, """
                SELECT count(*) FROM _kinds WHERE
                    (name='download' AND key_meaning='<browser>/<profile_id>/<download_id>') OR
                    (name='bookmark' AND key_meaning='<browser>/<profile_id>/<bookmark_id>') OR
                    (name='page' AND key_meaning='<browser>/<profile_id>/<url>')
                """) == 3, "browser object keys include the browser and profile");
        Check(SegmentContract.Version == 5 && Number(db, "SELECT contract_version FROM _segment") == SegmentContract.Version &&
            !SegmentDb.Columns(db, "_kinds").ContainsKey("version"), "current contract stores no per-kind version");
    }
    Console.WriteLine($"PASS: all {schemas.Length} declared stream schemas pass drift, registration and segment contract checks");
    var host = Path.Combine(root, "Host/Cli/bin/Debug/net11.0/orisumi.dll");
    var hostDescription = await ProgramDescription.Read(RunProcess.Dotnet, [host], default);
    Check(hostDescription is { Name: "host", Arguments: null }, "host describes only its name and identity");
    await DescriptionShape(host, "identity", "name");
    await InvalidDescription("""{"name":"host","identity":"1","arguments":["capture"]}""");
    await InvalidDescription("""{"name":"browser","identity":"1"}""");
    await InvalidDescription("""{"name":"browser","identity":"1","arguments":[]}""");
    await InvalidDescription("""{"name":"browser","identity":"1","arguments":["capture",null]}""");
    Console.WriteLine("PASS: host describe fields and invalid program descriptions");
    foreach (var project in projects)
    {
        var source = project;
        Check(solution.Count(path => path == $"Collectors/{project}/{prefix}{project}.csproj") == 1,
            project + " appears in Orisumi.slnx once");
        var name = source.ToLowerInvariant();
        Check(DeclaredSchemas.For("facts", name) != null, $"missing declared schema for {name}");
        if (!Platforms.Runs(name, Platforms.CurrentRid)) continue;
        var projectDirectory = Path.Combine(root, "Collectors", project) + Path.DirectorySeparatorChar;
        var program = programs.Single(program => program.Path.StartsWith(projectDirectory, StringComparison.Ordinal));
        Check(program.Description.Name == name && Path.GetFileName(program.Path) == $"orisumi-{name}.dll", project + " executable and describe name");
        if (expectedArguments.TryGetValue(name, out var arguments))
            Check(program.Description.Arguments!.SequenceEqual(arguments), project + " describe arguments");
        await DescriptionShape(program.Path, "arguments", "identity", "name");
        var assembly = Assembly.LoadFrom(program.Path);
        Check(program.Description.Identity == BuildIdentity.Read(assembly) &&
            System.Text.RegularExpressions.Regex.IsMatch(program.Description.Identity, @"^[0-9a-f]{40}$"),
            source + " describe reports the build identity");
        Console.WriteLine($"PASS: describe {name} {program.Description.Identity} [{string.Join(", ", program.Description.Arguments!)}]");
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
