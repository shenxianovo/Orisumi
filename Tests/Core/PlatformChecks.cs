using Orisumi.Capture.Segments;
using Orisumi.Capture.Schemas;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orisumi.Capture.Storage;
using Orisumi.Core;

internal static class PlatformChecks
{
    internal static async Task Run()
    {
        var host = HostIdentity.Read();
        if (OperatingSystem.IsMacOS())
        {
            Check(host is { Platform: "macos", HardwareUuid.Length: 36, BootId: not null, UserId: not null, UserName.Length: > 0,
                MachineGuid: null, UserSid: null }, "macOS identity reads the hardware UUID, boot session and user");
        }
        else
        {
            Check(host is { Platform: "windows", UserId: null, UserSid.Length: > 0, MachineGuid.Length: > 0, UserName.Length: > 0 },
                "Windows identity reads MachineGuid and the user SID");
        }

        var withPlaceholder = host with { Platform = "windows", HardwareUuid = Guid.Empty.ToString(), MachineGuid = "machine-A" };
        Check(withPlaceholder.MatchesDatabase("windows", null, "machine-A") && !withPlaceholder.MatchesDatabase("windows", Guid.Empty.ToString(), "machine-B"),
            "a placeholder SMBIOS UUID falls back to MachineGuid");
        var unknown = withPlaceholder with { MachineGuid = null };
        Check(!unknown.MatchesDatabase("windows", "foreign", null) &&
              !unknown.MatchesDatabase("windows", null, "machine-A") &&
              !unknown.MatchesDatabase("windows", null, null) &&
              !(unknown with { Platform = "macos", HardwareUuid = null }).MatchesDatabase("macos", "foreign", null),
            "an unidentified host cannot claim same-platform streams");
        Console.WriteLine($"PASS: {host.Platform} host identity (hardware UUID {host.HardwareUuid ?? "unknown"})");

        var temp = Directory.CreateTempSubdirectory("orisumi-platform-");
        try
        {
            var store = new Store(temp.FullName);
            Check(store.ReadSegmentStreamId("facts", "codex") == null && !Directory.Exists(store.State), "read-only pointer lookup");
            (string Id, string Path) Open()
            {
                using var writer = new SegmentStreamWriter(store.Root, CodexSchema.Schema, "test");
                return (writer.StreamId, writer.CurrentPath);
            }
            var original = Open();
            Check(original == Open(), "same host reuses stream");
            using (var db = DatabaseSnapshot.OpenStandalone(original.Path))
            using (var cmd = db.CreateCommand())
                Check(cmd.Scalar("SELECT count(*) FROM _segment WHERE platform=$p0 AND hardware_uuid IS $p1 AND machine_guid IS $p2",
                    host.Platform, host.HardwareUuid, host.MachineGuid) is 1L, "segment bound to current host");

            var pointer = store.SegmentPointerFile("facts", "codex");
            var valid = File.ReadAllText(pointer);
            foreach (var damaged in new[] { "{", "{}", valid.Replace(original.Id, "x"), valid.Replace(host.Platform, "linux") })
            {
                File.WriteAllText(pointer, damaged);
                foreach (var read in new Action[] { () => store.ReadSegmentStreamId("facts", "codex"), () => Open() })
                {
                    try { read(); throw new Exception("accepted damaged pointer"); }
                    catch (InvalidDataException) { }
                }
            }
            var foreign = JsonNode.Parse(valid)!;
            foreign["hardwareUuid"] = Guid.NewGuid().ToString();
            foreign["machineGuid"] = Guid.NewGuid().ToString();
            File.WriteAllText(pointer, foreign.ToJsonString());
            var moved = Open();
            Check(moved.Id != original.Id && File.Exists(original.Path), "changed hardware starts a new stream");
            File.Delete(moved.Path);
            Check(Open().Id != moved.Id, "deleted segment never reused");
            var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            {
                using var writer = new SegmentStreamWriter(store.Root, BrowserSchema.Schema, "test", lockIdentity: $"profile{i}");
                return writer.StreamId;
            })));
            Check(ids.Distinct().Count() == 1, "concurrent first opens share stream");

            var anonymous = host with { HardwareUuid = null, MachineGuid = null };
            Check(anonymous.CompareDatabase(host.Platform, host.HardwareUuid, host.MachineGuid) == HostMatch.Unknown &&
                anonymous.CompareDatabase("android", null, null) == HostMatch.Foreign &&
                host.CompareDatabase(host.Platform, host.HardwareUuid, host.MachineGuid) == HostMatch.Local,
                "unknown host identity differs from a platform mismatch");
            var current = store.ReadSegmentStreamId("facts", "codex");
            foreach (var stream in FactStream.Read(store, "codex"))
            {
                using var db = DatabaseSnapshot.Open(stream.Paths.Single(), Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite);
                using var cmd = db.CreateCommand();
                cmd.Execute("UPDATE _segment SET hardware_uuid=NULL, machine_guid=NULL");
            }
            var unkeyed = JsonNode.Parse(File.ReadAllText(pointer))!;
            unkeyed["hardwareUuid"] = unkeyed["machineGuid"] = null;
            File.WriteAllText(pointer, unkeyed.ToJsonString());
            var streams = FactStream.Read(store, "codex").ToArray();
            Check(streams.Length == 2 && streams.Single(s => s.Host.IsThisHost(anonymous)).Id == current &&
                streams.All(s => !s.Host.IsThisHost(host)), "two unkeyed streams are distinct even on the same platform");

            var bound = streams.Single(s => s.Id == current).Host;
            Check(!bound.WithLocalPointer(store, "facts", "codex", original.Id).IsThisHost(anonymous),
                "current-pointer evidence cannot be reused for another stream");

            var log = Path.Combine(temp.FullName, "log.jsonl");
            var renamed = log + ".old";
            File.WriteAllText(log, "{\"n\":1}\n");
            using var reader = new JsonlReader(log);
            File.Move(log, renamed);
            File.WriteAllText(log, "{\"n\":2}\n");
            using var movedReader = new JsonlReader(renamed);
            using var replacementReader = new JsonlReader(log);
            Check(movedReader.Identity == reader.Identity && replacementReader.Identity != reader.Identity,
                "file identity survives rename and changes on replacement while the old file is open");
            Console.WriteLine("PASS: open file identity");

            // A reader holding the file (as `capture status` holds status.json) must not stop the writer replacing it.
            var state = Path.Combine(temp.FullName, "status.json");
            File.WriteAllText(state, "old");
            using (var held = AtomicFile.OpenText(state))
            {
                File.WriteAllText(state + ".new", "new");
                AtomicFile.Replace(state + ".new", state);
                Check(held.ReadToEnd() == "old" && File.ReadAllText(state) == "new" && !File.Exists(state + ".new"),
                    "replacing a file that is open keeps the reader on the old content");
            }
            using (var held = AtomicFile.OpenText(state))
            {
                File.Delete(state);
                Check(held.ReadToEnd() == "new", "removing sync configuration during a read does not interrupt either operation");
            }
            Console.WriteLine("PASS: atomic replace while read");
        }
        finally { temp.Delete(recursive: true); }

        // File.Move with overwrite fails on Windows while the target is open; shared code replaces through AtomicFile.
        var moves = Directory.EnumerateFiles(".", "*.cs", SearchOption.AllDirectories)
            .Select(path => path.Replace('\\', '/'))
            .Where(path => !path.Contains("/bin/") && !path.Contains("/obj/") && !path.StartsWith("./Tests/") && !path.StartsWith("./.claude/") && !path.Contains("/Platforms/MacOS/"))
            .Where(path => Regex.IsMatch(File.ReadAllText(path), @"\.Move(To)?\([^;]*,\s*(overwrite:\s*)?true\)"))
            .ToList();
        Check(moves.Count == 0, $"replace files with AtomicFile.Replace, not File.Move overwrite: {string.Join(", ", moves)}");
    }
}
