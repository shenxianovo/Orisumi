using System.CommandLine;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Query;

internal static class RulesChecks
{
    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-rules-");
        var stdin = Console.In;
        try
        {
            var store = new Store(temp.FullName);
            Directory.CreateDirectory(store.FactsRoot);
            using var output = new StringWriter();
            var cli = Commands.Create(null, output);
            Check((await Invoke("rules")).Contains("暂无声明"), "empty rules text");
            const string rules = """{"rules":[{"field":"window_title","pattern":" [0-9]+$","replacement":"","why":"Remove task number"}]}""";
            Console.SetIn(new StringReader(rules));
            var file = Path.Combine(temp.FullName, "edited rules.json");
            try
            {
                await Invoke("rules", "edit", "--file", file, "--from-stdin");
                throw new Exception("accepted both --file and --from-stdin");
            }
            catch (ArgumentException e) when (e.Message.Contains("--file") && e.Message.Contains("--from-stdin")) { }
            await Invoke("rules", "edit", "--from-stdin", "--note", "initial");
            var id = store.StatementStreams().Single();
            var listing = await Invoke("rules", "--json", "--time-zone", "Asia/Tokyo");
            Check(listing == await Invoke("rules", "list", "--json", "--time-zone", "Asia/Tokyo"), "rules and rules list share the same JSON contract");
            using (var list = JsonDocument.Parse(listing))
            {
                var row = list.RootElement.EnumerateArray().Single();
                Check(row.EnumerateObject().Select(p => p.Name).SequenceEqual(["key", "kind", "body_json", "note", "at", "stream", "seq", "version"]) &&
                    row.GetProperty("version").GetInt64() == 1 &&
                    row.GetProperty("at").GetString() == QueryRange.Format(Rules.Active(store)["rule/titles"].At, QueryRange.ResolveZone("Asia/Tokyo")) &&
                    row.GetProperty("stream").GetString() == id &&
                    row.GetProperty("key").GetString() == "rule/titles" && row.GetProperty("body_json").GetString() == rules &&
                    row.GetProperty("note").GetString() == "initial", "rules JSON contract");
            }

            var path = store.LatestSegments("statements", "statements", id).Single().Path;
            File.WriteAllText(file, rules.Replace("{", "{\n ", StringComparison.Ordinal));
            var counts = Counts();
            Check((await Invoke("rules", "edit", "--file", file)).Contains("未修改") && counts == Counts(), "no-op creates neither run nor statement");
            await Invoke("rules", "edit", "--file", file, "--note", "changed rationale");
            Check(Scalar("SELECT kind IS NULL AND body_json IS NULL AND version=2 AND note='changed rationale' FROM statement ORDER BY seq DESC LIMIT 1") is 1L,
                "note-only edits append a sparse patch");
            counts = Counts();
            foreach (var body in new[]
            {
                """{"rules":[{"field":"window_title","pattern":"[","replacement":"x"}]}""",
                """{"rules":[],"extra":true}""",
                """{"rules":[],"rules":[]}""",
                """{"rules":[{"field":"window_title","appId":"app","pattern":"x","replacement":""}]}""",
                """{"rules":[{"field":"tab_title","pattern":"x","pattern":"y","replacement":""}]}""",
                """{"rules":[{"field":"tab_title","pattern":"x","replacement":"","why":false}]}"""
            })
            {
                File.WriteAllText(file, body);
                await Reject<InvalidDataException>();
            }
            File.WriteAllText(file, "{");
            await Reject<JsonException>();
            Check(counts == Counts(), "validation happens before writing");
            File.WriteAllText(file, """{"text":"test"}""");
            await Invoke("rules", "edit", "--kind", "note", "memo", "--file", file);
            using (var list = JsonDocument.Parse(await Invoke("rules", "list", "--kind", "note", "--json")))
                Check(list.RootElement.EnumerateArray().Single().GetProperty("key").GetString() == "memo", "file and kind filtering");

            var now = DateTimeOffset.Parse("2026-03-04T12:00:00Z").ToUnixTimeMilliseconds();
            using (var desktop = new SegmentStreamWriter(store.Root, DesktopSchema.For("macos"), "test", clockUtcMs: () => now))
            {
                desktop.Run(r =>
                {
                    r.WriteState("process", "p", "set", now, null, new Dictionary<string, object?> { ["app_name"] = "Terminal" });
                    r.WriteState("window", "w", "set", now, null, new Dictionary<string, object?> { ["process"] = "p", ["title"] = "Task 42" });
                    return r.WriteState("focus", "", "set", now, null, new Dictionary<string, object?> { ["process"] = "p", ["window"] = "w" });
                });
                now += 100;
            }
            Check(await Title() == "Task", "day reads edited statements");
            File.Delete(store.SegmentPointerFile("statements", "statements"));
            await Invoke("rules", "delete", "rule/titles", "--note", "retired");
            Check(await Title() == "Task 42", "new stream tombstone masks older stream");
            Check((await Invoke("rules", "delete", "rule/titles")).Contains("未修改"), "deleting inactive key is a no-op");
            Check((await Invoke("rules", "list")).Contains("memo [note]"), "list text includes remaining statement");

            // rule/titles must reject non-title_rules kind before opening writer.
            counts = Counts();
            File.WriteAllText(file, "{}");
            try { await Invoke("rules", "edit", "--kind", "note", "--file", file); throw new Exception("accepted wrong kind for rule/titles"); }
            catch (ArgumentException) { }
            Check(counts == Counts(), "wrong kind for rule/titles rejected before writing");

            // rule/devices merges hosts and names them.
            var here = await Device();
            Check(here.Name == HostIdentity.Read().HostName && here.ThisHost, "a host without a rule keeps its key and name");
            foreach (var (body, why) in new[]
            {
                ("""{"rules":[]}""", "missing devices"),
                ("""{"devices":[],"extra":true}""", "unknown root field"),
                ("""{"devices":[],"devices":[]}""", "duplicate devices"),
                ("""{"devices":[{"hosts":["db:a"],"label":"A"}]}""", "unknown device field"),
                ("""{"devices":[{"hosts":["db:a"],"hosts":["db:b"]}]}""", "duplicate hosts property"),
                ("""{"devices":[{"hosts":[]}]}""", "no hosts"),
                ("""{"devices":[{"name":"","hosts":["db:a"]}]}""", "empty name"),
                ("""{"devices":[{"hosts":["db:a"]},{"hosts":["db:a"]}]}""", "host listed twice"),
                ("""{"devices":[{"id":"x","hosts":["db:a"]},{"id":"x","hosts":["db:b"]}]}""", "shared id"),
                ("""{"devices":[{"id":"db:b","hosts":["db:a"]}]}""", "id naming an unlisted host"),
                ("""{"devices":[{"hosts":["macos:a","windows:b"]}]}""", "two platforms")
            })
            {
                counts = Counts();
                File.WriteAllText(file, body);
                try { await Invoke("rules", "edit", "rule/devices", "--file", file); throw new Exception($"accepted {why}"); }
                catch (InvalidDataException) { }
                Check(counts == Counts(), $"{why} rejected before writing");
            }
            // A stream without host identifiers is a device of its own until a rule merges it.
            long sessionSeq;
            using (var other = new SegmentStreamWriter(store.Root, ClaudeSchema.Schema, "test", clockUtcMs: () => now))
                sessionSeq = other.Run(r => r.WriteState("session", "s", "set", now, null, new Dictionary<string, object?> { ["custom_title"] = "Elsewhere" }));
            var moved = store.LatestSegments("facts", "claude", store.FactStreams("claude").Single()).Single().Path;
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = moved, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE _segment SET hardware_uuid=NULL,machine_guid=NULL; UPDATE _runs SET host_json=NULL";
                cmd.ExecuteNonQuery();
            }
            var stream = store.FactStreams("claude").Single();
            var spare = "db:" + stream;
            var sessionRef = $"claude/{stream}/{sessionSeq}";
            Check((await Devices()).Select(d => d.Key).ToHashSet().SetEquals([here.Key, spare]), "two hosts before merging");
            using (var shown = JsonDocument.Parse(await Invoke("show", sessionRef)))
                Check(shown.RootElement.GetProperty("device").GetString() == spare &&
                    shown.RootElement.GetProperty("device_name").ValueKind == JsonValueKind.Null, "show preserves an unknown device name");
            File.WriteAllText(file, $$"""{"devices":[{"name":"Desk","hosts":["{{here.Key}}","{{spare}}"]}]}""");
            await Invoke("rules", "edit", "rule/devices", "--file", file);
            Check(await Device() == (here.Key, "Desk", true), "merged under the first host with the given name");
            using (var shown = JsonDocument.Parse(await Invoke("show", sessionRef)))
                Check(shown.RootElement.GetProperty("device").GetString() == here.Key &&
                    shown.RootElement.GetProperty("device_name").GetString() == "Desk", "show applies device rules");
            File.WriteAllText(file, $$"""{"devices":[{"id":"desk","hosts":["{{spare}}","{{here.Key}}"]}]}""");
            await Invoke("rules", "edit", "rule/devices", "--file", file);
            Check(await Device() == ("desk", here.Name, true), "own id, observed name");
            await Invoke("rules", "delete", "rule/devices");

            // ParseEditor handles bare spaces in executable path and quoted arguments without shell execution.
            var spaceEditor = Path.Combine(temp.FullName, "my editor script");
            File.WriteAllText(spaceEditor, "#!/bin/sh\nexit 1\n");
            var parsedBare = RulesCommand.ParseEditor(spaceEditor);
            Check(parsedBare.FileName == spaceEditor && parsedBare.Arguments.Length == 0, "bare path with spaces parsed as executable");
            var parsedQuoted = RulesCommand.ParseEditor("\"my code\" --wait 'arg two'");
            Check(parsedQuoted.FileName == "my code" && parsedQuoted.Arguments.SequenceEqual(["--wait", "arg two"]), "quoted args parsed cleanly");

            // Logical version outranks the wall clock, including deletes and edits after clock rollback.
            var conflictStore = new Store(Path.Combine(temp.FullName, "conflict"));
            Directory.CreateDirectory(conflictStore.FactsRoot);
            var future = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60_000;
            using (var streamA = new SegmentStreamWriter(conflictStore.Root, StatementsSchema.Schema, "test"))
            {
                Set(streamA, "k", 100, 1, "A");
                streamA.Run(r => r.WriteState("statement", "k", "gone", 80, "cli",
                    new Dictionary<string, object?> { ["version"] = 2L }));
                Set(streamA, "tie", 100, 1, "A");
            }
            File.Delete(conflictStore.SegmentPointerFile("statements", "statements"));
            using (var streamB = new SegmentStreamWriter(conflictStore.Root, StatementsSchema.Schema, "test"))
            {
                Set(streamB, "k", future, 2, "B");
                Set(streamB, "future", future, 8, "F");
                Set(streamB, "tie", 90, 1, "B");
            }
            var conflicts = Rules.Latest(conflictStore);
            Check(conflicts["k"].Gone && conflicts["k"].Row.Seq == 2, "seq breaks a version tie after rollback");
            Check(conflicts["tie"].Row.StreamId == conflictStore.StatementStreams().Max(StringComparer.Ordinal),
                "stream id breaks a version and seq tie");
            File.Delete(conflictStore.SegmentPointerFile("statements", "statements"));
            output.GetStringBuilder().Clear();
            Check(await cli.Parse(["--store", conflictStore.Root, "rules", "delete", "future"]).InvokeAsync(
                new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0 &&
                !Rules.Active(conflictStore).ContainsKey("future") &&
                Rules.Latest(conflictStore)["future"].Row is { Version: 9 } deleted && deleted.At < future,
                "delete advances the peer version while keeping real time");
            File.WriteAllText(file, "\"G\"");
            Check(await cli.Parse(["--store", conflictStore.Root, "rules", "edit", "--kind", "note", "future", "--file", file]).InvokeAsync(
                new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0 &&
                Rules.Active(conflictStore)["future"] is { Version: 10, BodyJson: "\"G\"" } recreated && recreated.At < future,
                "re-created key advances past the tombstone");

            static void Set(SegmentStreamWriter writer, string key, long at, long version, string value) =>
                writer.Run(r => r.WriteState("statement", key, "set", at, "cli", new Dictionary<string, object?>
                    { ["kind"] = "note", ["body_json"] = System.Text.Json.Nodes.JsonValue.Create(value)!.ToJsonString(), ["version"] = version }));

            Console.WriteLine("PASS: statements CLI, day integration, device merging and naming, validation, no-op edits, rollback conflict, editor parsing and cross-stream deletes");

            async Task<(string Key, string? Name, bool ThisHost)[]> Devices()
            {
                using var doc = JsonDocument.Parse(await Invoke("overview"));
                return [.. doc.RootElement.GetProperty("devices").EnumerateArray().Select(d =>
                    (d.GetProperty("device").GetString()!, d.GetProperty("device_name").GetString(), d.GetProperty("this_host").GetBoolean()))];
            }
            async Task<(string Key, string? Name, bool ThisHost)> Device() => (await Devices()).Single();
            async Task<string> Title()
            {
                using var doc = JsonDocument.Parse(await Invoke("day", "--date", "2026-03-04", "--time-zone", "UTC"));
                return doc.RootElement.GetProperty("devices")[0].GetProperty("attention")[0].GetProperty("title").GetString()!;
            }
            async Task<string> Invoke(params string[] args)
            {
                output.GetStringBuilder().Clear();
                var code = await cli.Parse(["--store", store.Root, .. args]).InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
                Check(code == 0, string.Join(' ', args));
                return output.ToString();
            }
            async Task Reject<T>() where T : Exception
            {
                try { await Invoke("rules", "edit", "--file", file); }
                catch (T) { return; }
                throw new Exception($"Expected {typeof(T).Name}");
            }
            string Counts() => (string)Scalar("SELECT (SELECT count(*) FROM _runs)||':'||(SELECT count(*) FROM statement)")!;
            object? Scalar(string sql)
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = sql;
                return cmd.ExecuteScalar();
            }
        }
        finally { Console.SetIn(stdin); DirectoryPaths.DeleteTreeWithSegments(temp); }
    }
}
