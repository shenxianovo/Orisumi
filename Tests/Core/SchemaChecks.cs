using System.Reflection;
using System.Xml.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Schemas;
using Orisumi.Cli;
using Orisumi.Core;

internal static class SchemaChecks
{
    internal static async Task Run()
    {
        var root = Environment.CurrentDirectory;
        var temporary = Directory.CreateTempSubdirectory("orisumi-schema-");
        const string prefix = "Orisumi.Collectors.";
        var projects = Directory.GetDirectories(Path.Combine(root, "Collectors"))
            .Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray();
        var solution = XDocument.Load(Path.Combine(root, "Orisumi.slnx")).Descendants("Project")
            .Select(project => (string?)project.Attribute("Path")).ToArray();
        var expected = Platforms.Collectors(Platforms.CurrentRid);
        var references = typeof(Commands).Assembly.GetReferencedAssemblies()
            .Where(reference => reference.Name!.StartsWith(prefix, StringComparison.Ordinal))
            .Select(reference => reference.Name![prefix.Length..].ToLowerInvariant()).Order(StringComparer.Ordinal);
        Check(references.SequenceEqual(expected.Order(StringComparer.Ordinal)), "the host references exactly this platform's collectors");
        Check(!typeof(StreamSchema).Assembly.GetReferencedAssemblies().Any(reference => reference.Name == "System.CommandLine"),
            "shared capture has no CLI dependency");
        var commands = Commands.Create();

        try
        {
            var expectedKinds = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["android"] = 9,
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
                        "x" or "bilibili" when kind.Name == "sync" => "profile",
                        "chatgpt" or "statements" => "global",
                        "x" when kind.Name is "tweet" or "user" or "post_metrics" => "global",
                        "bilibili" when kind.Name is "media" or "part" or "user" or "comment" => "global",
                        "x" or "bilibili" or "xiaomi" => "account",
                        _ => "device"
                    };
                    var observation = kind.Shape == KindShape.Event ? "event" :
                        schema.Source is "x" or "bilibili" or "chatgpt" or "statements" || kind.Name is "app" or "wifi" or "thread" or "conversation" or "page"
                        ? "sampled" : "continuous";
                    Check(Number(db, $"SELECT count(*) FROM _kinds WHERE name='{kind.Name}' AND observation='{observation}' AND identity_scope='{expectedScope}'") == 1,
                        $"{schema.Source}.{kind.Name} observation and identity scope");
                    if (schema.Source is "x" or "bilibili" && kind.Name == "sync")
                        Check(kind.Fields.Select(f => f.Name).SequenceEqual(["sync_id", "trigger", "started_at", "ended_at", "result"]),
                            $"{schema.Source}.sync stores only the site result");
                    if (schema.Source == "browser" && kind.Name == "collector_tab")
                        Check(kind.MinimalEnvelope && kind.Fields is [{ Name: "tab", NotNull: true }],
                            "collector tab markers contain only the tab key");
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
            Check(hostDescription is { Name: "host" }, "host describes only its name and identity");
            await DescriptionShape(host, "identity", "name");
            Check(await ReadDescription("""{"name":"host","identity":"1","arguments":["capture"]}""") is { Name: "host", Identity: "1" },
                "describe accepts additional fields from a newer host");
            await InvalidDescription("{");
            await InvalidDescription("""{"name":"browser","identity":"1"}""");
            await InvalidDescription("""{"name":"host","identity":""}""");
            Check(hostDescription.Identity == Commands.HostBuild && System.Text.RegularExpressions.Regex.IsMatch(hostDescription.Identity, @"^[0-9a-f]{40}$"),
                "describe reports the host build identity");
            Console.WriteLine("PASS: host describe fields and invalid program descriptions");
            foreach (var project in projects)
            {
                var source = project;
                Check(solution.Count(path => path == $"Collectors/{project}/{prefix}{project}.csproj") == 1,
                    project + " appears in Orisumi.slnx once");
                var name = source.ToLowerInvariant();
                Check(DeclaredSchemas.For("facts", name) != null, $"missing declared schema for {name}");
                var command = commands.Subcommands.SingleOrDefault(command => command.Name == name);
                if (!expected.Contains(name))
                {
                    Check(command is null, $"unavailable collector {name} omitted");
                    continue;
                }
                Check(command?.Subcommands.Any(c => c.Name == "capture") == true &&
                    commands.Parse([name, "capture"]).Errors.Count == 0, $"{name} capture is registered");
                if (name is "macos" or "windows")
                    Check(commands.Parse([name, "capture", "1", "--afk-threshold", "30"]).Errors.Count == 0 &&
                        commands.Parse([name, "foreground"]).Errors.Count != 0 && commands.Parse([name, "capture", "--windows"]).Errors.Count != 0,
                        "desktop observations use a single capture command");
                if (name == "sync") Check(commands.Parse(["sync", "now", "--wait", "--peer", "127.0.0.1:1234"]).Errors.Count == 0, "sync now");
                if (name == "xiaomi") Check(commands.Parse(["xiaomi", "login"]).Errors.Count == 0, "xiaomi login");
                Console.WriteLine($"PASS: {name} capture is built into the host");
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

        static Task<ProgramDescription> ReadDescription(string json) =>
            ProgramDescription.Read("fixture", [], default, (_, _, output, _) =>
            {
                output!.WriteLine(json);
                return Task.FromResult(0);
            });

        static async Task InvalidDescription(string json)
        {
            try { await ReadDescription(json); }
            catch (InvalidDataException) { return; }
            throw new Exception("accepted invalid describe payload " + json);
        }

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
    }
}
