using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Orisumi.Collectors.MacOS;
using Orisumi.Core;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Schemas;

internal static class MacOSObservationChecks
{
    internal static async Task Run(string[] args)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var run = typeof(MacOSForeground).GetMethod("RunObserver", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string, string, int?, bool, int?, bool, bool, bool, bool, Task<int>>>();
        if (args is ["receiver", var helper, var childStore])
        {
            Environment.ExitCode = await run(helper, childStore, null, false, null, false, false, false, false);
            return;
        }

        var root = Directory.GetCurrentDirectory();
        var temp = Directory.CreateTempSubdirectory("orisumi-macos-observation-");
        try
        {
            // Hash and compile the same bytes even if a source is edited while the checks are running.
            var native = temp.CreateSubdirectory("Native").FullName;
            foreach (var source in Directory.GetFiles(Path.Combine(root, "Collectors/MacOS/Native"), "*.swift"))
                File.Copy(source, Path.Combine(native, Path.GetFileName(source)));
            string? toolchain = null;

            var failureSource = Path.Combine(temp.FullName, "CaptureFailure.swift");
            File.WriteAllText(failureSource, """
                import Foundation

                func captureForeground(in events: ObservationEvents, seconds: Int?, captureWindows: Bool,
                                       afkThresholdMS: Int64, captureInput: Bool, mediaChannels: Set<MediaChannel>) throws {
                    try events.appendReadFailure("windows", String(repeating: "x", count: 512 * 1024), at: Date())
                    try events.flush()
                    throw ObservationPipe.Failure.backpressure
                }
                """);
            var failingObserver = await CompileObserver("failing-observer", failureSource, "ForegroundCapture.swift");
            using (var draining = Start(failingObserver, [], redirect: true))
            {
                var error = await draining.StandardError.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check(error?.Contains("backlog exceeded its limit") == true, "the real entry point reports the failure");
                var batch = await draining.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await draining.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check(draining.ExitCode == 1 && batch is { Length: > 512 * 1024 } && batch.EndsWith("]}"),
                    "a failed helper flushes the already queued batch when its reader catches up");
            }
            using (var blockedFailure = Start(failingObserver, [], redirect: true))
            {
                await blockedFailure.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check(blockedFailure.ExitCode == 1, "failure drain times out if stdout goes unread");
            }
            Console.WriteLine("PASS: native failure drains queued output with a bounded wait");

            var fixture = await Compile("macos_observation");
            var applications = Wrapper("applications", $"exec '{fixture}' applications");
            var store = Path.Combine(temp.FullName, "observation-store");
            Check(await run(applications, store, null, true, 10, true, false, false, false) == 1,
                "a truncated batch fails the resident run");
            Check(await run(fixture, store, null, false, 10, false, true, true, true) == 0, "media fixture completes");
            using var connection = Open(store);
            Check(Number("SELECT COUNT(*) FROM process WHERE pid=123456789") == 2 &&
                Number("SELECT COUNT(*) FROM process WHERE pid=123456788") == 2, "unverified process identity ends at observation gaps");
            Check(Number("SELECT COUNT(*) FROM channel WHERE mode IS NOT NULL") == 2, "unchanged method is not rewritten");
            Check(Number("SELECT COUNT(*) FROM _runs") == 2, "both runs are retained");
            Check(Values("""
                SELECT coalesce(policy,'unknown') FROM process WHERE key IN (SELECT key FROM process WHERE pid=123456787)
                AND (policy IS NOT NULL OR unknown='policy') ORDER BY seq
                """) == "regular,accessory,regular,regular,unknown,regular,prohibited", "policy changes and unknown are sparse");
            Check(Number("SELECT count(*) FROM audio_session WHERE direction='both' AND pid=1234 AND executable_path='/Applications/Google Chrome.app/helper'") >= 2,
                "audio client identity is retained");
            Check(Number("SELECT count(*) FROM audio_session WHERE input_active=1") > 0 &&
                Number("SELECT count(*) FROM audio_session WHERE output_active=1") > 0, "independent microphone and output observations");
            Check(Number("SELECT count(*) FROM audio_session WHERE via='link' AND process IN (SELECT key FROM process WHERE app_id='com.google.Chrome')") > 0,
                "audio attribution arrives as an append-only link");
            Check(Number("SELECT count(*) FROM camera WHERE key='fixture-camera' AND object_id IN (17,18)") == 2 &&
                Number("SELECT count(*) FROM camera WHERE key='fixture-camera' AND op='gone'") == 1, "camera key survives reattachment");
            Check(Number("SELECT confirmed_until_at FROM _runs WHERE stop_reason='failed'") == 1009000,
                "partial batch preserves last committed confirmation");
            Check(Number("SELECT count(*) FROM _coverage WHERE start_at=1002000 AND scope='windows' AND detail='read_failed'") == 1 &&
                Number("SELECT count(*) FROM _coverage WHERE evidence='read_failed' AND detail LIKE '%incomplete JSONL batch'") == 1,
                "source and transport failures retain scope and detail");

            var facts = await Compile("macos_facts");
            var factsStore = Path.Combine(temp.FullName, "facts-store");
            Check(await run(facts, factsStore, null, true, null, true, false, false, false) == 0, "facts fixture completes");
            using (var db = Open(factsStore))
            {
                Check(NumberOn(db, "SELECT count(*) FROM process WHERE pid IS NOT NULL") == 2, "PID reuse creates a new process");
                Check(ValuesOn(db, "SELECT coalesce(title,'?') FROM window WHERE op='set' ORDER BY seq") == "A,B,C,", "focus and title changes");
                Check(NumberOn(db, "SELECT count(*) FROM window WHERE op='gone'") == 3 &&
                    !SegmentFolder.FoldLatest([db.DataSource], "window").Any() &&
                    !SegmentFolder.FoldLatest([db.DataSource], "focus").Any(), "all ended focus instances and focus state are retired");
                Check(NumberOn(db, "SELECT count(*) FROM focus WHERE window=''") == 1 &&
                    NumberOn(db, "SELECT count(*) FROM focus WHERE unknown='window'") == 1, "empty and unknown focus differ");
                Check(ValuesOn(db, "SELECT available FROM channel ORDER BY seq") == "1,0,1", "only channel transitions are recorded");
                Check(NumberOn(db, """
                    SELECT count(*) FROM _runs WHERE json_extract(config_json,'$.windows') AND json_extract(config_json,'$.input')
                      AND json_extract(config_json,'$.afkThresholdMs')=300000 AND stop_reason='completed'
                    """) == 1, "config and completion");
                Check(NumberOn(db, "SELECT count(*) FROM key_press WHERE code=42 AND mods=131072 AND held_ms IS NULL") == 1 &&
                    NumberOn(db, "SELECT count(*) FROM mouse_press WHERE x=-42.25 AND y=314.5 AND held_ms IS NULL") == 1 &&
                    NumberOn(db, "SELECT count(*) FROM mouse_press WHERE button=1 AND held_ms BETWEEN 99 AND 101 AND up_x=30 AND up_y=40") == 1,
                    "input completions use original press time and preserve missing releases");
                Execute(db, """
                    CREATE TRIGGER reject_title BEFORE INSERT ON window
                    BEGIN SELECT RAISE(ABORT,'title marker rejected'); END;
                    """);
            }
            Check(await run(facts, factsStore, null, true, null, true, false, false, false) == 1, "failed storage ends the run");
            using (var db = Open(factsStore))
                Check(NumberOn(db, """
                    SELECT COUNT(*) FROM _runs r JOIN _coverage f USING(run)
                    WHERE r.stop_reason='failed' AND r.confirmed_until_at IS NULL AND f.detail LIKE '%title marker rejected%'
                      AND NOT EXISTS (SELECT 1 FROM process p WHERE p.run=r.run)
                    """) == 1, "a failed batch rolls back its facts and leaves error evidence");

            var channels = await Compile("macos_channels");
            var channelsStore = Path.Combine(temp.FullName, "channels-store");
            Check(await run(channels, channelsStore, null, true, null, true, false, false, true) == 0, "channel contract");
            using (var db = Open(channelsStore))
            {
                Check(ValuesOn(db, """
                    SELECT json_extract(detail,'$.path') FROM _coverage WHERE mode='drift' AND evidence='schema_broken'
                    ORDER BY json_extract(detail,'$.path')
                    """) == "responsibility_symbol,screen_lock.key,screen_lock.value", "native schema failures reach coverage");
                Check(NumberOn(db, "SELECT count(*) FROM key_press WHERE code=12 AND held_ms IS NOT NULL") == 1, "paired key release");
                Check(ValuesOn(db, "SELECT DISTINCT app_id FROM process WHERE pid IS NOT NULL ORDER BY pid")
                    == "fixture.editor,fixture.browser,fixture.promoted,fixture.foreground-accessory,fixture.sampled-policy", "observed process identities");
                var liveProcs = SegmentFolder.FoldLatest([db.DataSource], "process");
                Check(liveProcs.Values.Any(p => Equals(p.Values.GetValueOrDefault("app_id"), "fixture.editor") &&
                    Equals(p.Values.GetValueOrDefault("policy"), "regular") && p.Values.ContainsKey("pid")),
                    "resumed verified process retains identity and policy after applications channel recovery");
                Check(NumberOn(db, "SELECT count(*) FROM window WHERE title='Loading…'") == 1, "loading title");
                Check(NumberOn(db, """
                    SELECT count(*) FROM focus w JOIN _coverage f ON w.run=f.run AND w.at=f.start_at WHERE w.via='read_failed' AND w.unknown='window'
                      AND f.scope='windows' AND f.detail='read_failed ax=-25205 pid=900002'
                    """) == 1, "unknown focus shares the original diagnostic time");
                Check(ValuesOn(db, "SELECT via || ':' || locked FROM system WHERE locked IS NOT NULL ORDER BY seq")
                    == "snapshot:0,transition:1,transition:0,snapshot:1", "screen lock initial values and transitions");
                Check(ValuesOn(db, "SELECT via || ':' || coalesce(display_asleep,'?') FROM system WHERE display_asleep IS NOT NULL OR unknown='display_asleep' ORDER BY seq")
                    == "snapshot:0,transition:1,transition:0,snapshot:?", "display sleep initial values and transitions");
            }
            // Compile the real entry point with denied permissions without changing TCC.
            var permissions = Path.Combine(temp.FullName, "Permissions.swift");
            File.WriteAllText(permissions, "func AXIsProcessTrusted() -> Bool { false }\nfunc CGPreflightListenEventAccess() -> Bool { false }\n");
            var observer = await CompileObserver("observer", permissions);
            var denied = Path.Combine(temp.FullName, "denied-store");
            Check(await run(observer, denied, 1, true, null, true, false, false, false) == 0, "observer finishes a timed run");
            using (var db = Open(denied))
                Check(NumberOn(db, """
                    SELECT (SELECT COUNT(*) FROM _coverage WHERE mode='permission' AND evidence='snapshot_denied')=2
                      AND (SELECT COUNT(*) FROM channel WHERE name IN ('windows','input') AND available=0)=2
                      AND EXISTS(SELECT 1 FROM focus WHERE process IS NOT NULL)
                      AND EXISTS(SELECT 1 FROM system WHERE afk_state IS NOT NULL)
                      AND EXISTS(SELECT 1 FROM system WHERE via='snapshot' AND (locked IS NOT NULL OR unknown='locked'))
                      AND EXISTS(SELECT 1 FROM system WHERE via='snapshot' AND (display_asleep IS NOT NULL OR unknown='display_asleep'))
                      AND EXISTS(SELECT 1 FROM _runs WHERE stop_reason='completed' AND confirmed_until_at IS NOT NULL)
                      AND (SELECT COUNT(*) FROM clock WHERE event_kind='snapshot' AND monotonic_ns > 0)=1;
                    """) == 1, "denied channels leave evidence while other channels capture and stop normally");

            using (var blocked = Start(facts, ["backpressure"], redirect: true))
            {
                await blocked.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Check(blocked.ExitCode == 1 && (await blocked.StandardError.ReadToEndAsync()).Contains("backlog exceeded its limit"),
                    "an unread pipe trips bounded backpressure without hanging");
            }

            foreach (var label in new[] { "signal", "receiver-crash", "observer-crash" })
            {
                var isolatedStore = Path.Combine(temp.FullName, label + "-store");
                var pidFile = Path.Combine(temp.FullName, label + ".pid");
                var tracked = Wrapper(label, $"echo $$ > '{pidFile}'\nexec '{observer}'");
                using var receiver = Start("dotnet", [Assembly.GetExecutingAssembly().Location, "MacOSObservation", "receiver", tracked, isolatedStore]);
                Process? child = null;
                try
                {
                    var ready = false;
                    for (var attempt = 0; attempt < 200 && !ready; attempt++)
                    {
                        await Task.Delay(50);
                        if (!File.Exists(pidFile) || !int.TryParse(File.ReadAllText(pidFile), out var pid)) continue;
                        child ??= Process.GetProcessById(pid);
                        if (!new Store(isolatedStore).FactStreams("macos").Any()) continue;
                        using var db = Open(isolatedStore);
                        ready = NumberOn(db, "SELECT COUNT(*) FROM _runs WHERE confirmed_until_at IS NOT NULL") == 1;
                    }
                    Check(ready && child != null, "receiver and observer recorded the initial round");
                    if (label == "receiver-crash") receiver.Kill();
                    else if (label == "observer-crash") child!.Kill();
                    else receiver.Signal(PosixSignal.SIGTERM);
                    await receiver.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    await child!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    using var result = Open(isolatedStore);
                    var correct = label switch
                    {
                        "receiver-crash" => NumberOn(result, "SELECT COUNT(*) FROM _runs WHERE stopped_at IS NULL") == 1,
                        "observer-crash" => receiver.ExitCode == 1 && NumberOn(result, """
                            SELECT COUNT(*) FROM _runs WHERE stop_reason='failed' AND error LIKE '%observer exited with code%'
                            """) == 1,
                        _ => receiver.ExitCode == 0 && NumberOn(result, "SELECT COUNT(*) FROM _runs WHERE stop_reason='completed'") == 1,
                    };
                    Check(correct, $"{label} leaves the correct run state and Swift exits");
                }
                finally
                {
                    if (!receiver.HasExited) receiver.Kill();
                    if (child is not null)
                    {
                        if (!child.HasExited) child.Kill();
                        child.Dispose();
                    }
                }
            }
            // Direct regression tests for macOS channel recovery ordering, rollover carry, input interruption epoch, and startup retirement.
            {
                var regStore = Path.Combine(temp.FullName, "regression-store");
                var regNow = new DateTimeOffset(2026, 11, 30, 23, 59, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
                var regNextMonth = new DateTimeOffset(2026, 12, 1, 0, 1, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
                string regSeg1, regSeg2;
                using (var w = new SegmentStreamWriter(regStore, DesktopSchema.For("macos"), "fixture", clockUtcMs: () => regNow))
                {
                    var obs = new MacOSObservations();
                    static System.Text.Json.JsonElement Batch(string json) => System.Text.Json.JsonDocument.Parse(json).RootElement;
                    w.Run(r =>
                    {
                        obs.Write(r, Batch($$"""
                            [
                              {"type":"channel","at":{{regNow}},"channel":"applications","available":true,"reason":"snapshot_received"},
                              {"type":"process","at":{{regNow}},"instance":"p1","pid":42,"bundle":"com.test.App","name":"App","launched":{{regNow - 1000}}},
                              {"type":"application","at":{{regNow}},"kind":"snapshot","instance":"p1","policy":"regular"},
                              {"type":"channel","at":{{regNow + 10}},"channel":"applications","available":false,"reason":"session_paused"},
                              {"type":"application","at":{{regNow + 20}},"kind":"snapshot","instance":"p1","policy":"regular"},
                              {"type":"channel","at":{{regNow + 20}},"channel":"applications","available":true,"reason":"snapshot_received"},
                              {"type":"channel","at":{{regNow + 25}},"channel":"windows","available":true,"reason":"snapshot_received"},
                              {"type":"window","at":{{regNow + 25}},"kind":"snapshot","instance":"p1","hasWindow":true,"title":"Doc"},
                              {"type":"channel","at":{{regNow + 26}},"channel":"windows","available":false,"reason":"read_failed"},
                              {"type":"window","at":{{regNow + 26}},"kind":"read_failed","instance":null,"hasWindow":null,"title":null},
                              {"type":"channel","at":{{regNow + 30}},"channel":"input","available":true,"reason":"started"},
                              {"type":"input_start","at":{{regNow + 31}},"input":1},
                              {"type":"channel","at":{{regNow + 32}},"channel":"input","available":false,"reason":"tap_interrupted"},
                              {"type":"channel","at":{{regNow + 33}},"channel":"input","available":true,"reason":"tap_reenabled"},
                              {"type":"mouse","at":{{regNow + 31}},"input":1,"kind":"button_down","button":0,"x":1.0,"y":2.0},
                              {"type":"input_start","at":{{regNow + 34}},"input":2},
                              {"type":"mouse","at":{{regNow + 34}},"input":2,"kind":"button_up","button":0,"x":3.0,"y":4.0}
                            ]
                            """));
                        return 0;
                    }, observedThrough: regNow + 40);
                    regSeg1 = w.CurrentPath;
                    regNow = regNextMonth;
                    w.Run(r => 0, observedThrough: regNow);
                    regSeg2 = w.CurrentPath;
                    var carried = SegmentFolder.FoldLatest([regSeg2], "process");
                    Check(carried.Count == 1 && Equals(carried.Values.Single().Values["policy"], "regular") &&
                        Equals(carried.Values.Single().Values["app_id"], "com.test.App"),
                        "Swift-ordered recovery retains policy and identity across rollover");
                    using var s1 = new SqliteConnection($"Data Source={regSeg1};Pooling=False");
                    s1.Open();
                    Check(NumberOn(s1, "SELECT count(*) FROM mouse_press WHERE button=0 AND held_ms IS NULL") == 1 &&
                        NumberOn(s1, "SELECT count(*) FROM mouse_press WHERE button=0 AND held_ms IS NOT NULL") == 0,
                        "buffered button_down across input tap interruption never pairs with post-recovery button_up");
                    Check(NumberOn(s1, "SELECT count(*) FROM focus WHERE unknown='window'") == 1,
                        "windows channel unavailable retires window without duplicating unknown=window row");
                    // Simulate crash (leave live process carried into regSeg2) then start a new run.
                }
                using (var w2 = new SegmentStreamWriter(regStore, DesktopSchema.For("macos"), "fixture", clockUtcMs: () => regNow))
                {
                    var obs2 = new MacOSObservations();
                    w2.Run(r =>
                    {
                        obs2.Write(r, System.Text.Json.JsonDocument.Parse($$"""
                            [{"type":"clock","at":{{regNow + 100}},"kind":"snapshot","monotonic":999}]
                            """).RootElement);
                        return 0;
                    }, observedThrough: regNow + 100);
                    Check(!SegmentFolder.FoldLatest([w2.CurrentPath], "process").Any(),
                        "new macOS collector run retires stale process keys at startup");
                }
            }

            foreach (var path in Directory.EnumerateFiles(temp.FullName, "*.sqlite", SearchOption.AllDirectories))
            {
                var check = SegmentChecker.Check(path);
                Check(check.Valid, $"{path}: {string.Join(", ", check.Errors)}");
            }
            Console.WriteLine("PASS: macOS JSONL, writer transactions, denied permissions, backpressure, and process shutdown");

            async Task<string> Compile(string fixtureName)
            {
                var directory = Directory.CreateDirectory(Path.Combine(temp.FullName, fixtureName));
                var main = Path.Combine(directory.FullName, "main.swift");
                File.Copy(Path.Combine(root, "Tests", fixtureName + ".swift"), main);
                return await CompileObserver(fixtureName, main, "main.swift");
            }

            async Task<string> CompileObserver(string name, string entry, string? replaced = null)
            {
                toolchain ??= string.Join('\n',
                    await Output("xcrun", ["swiftc", "--version"]),
                    await Output("xcrun", ["--show-sdk-path"]));
                string[] sources = [entry, .. Directory.GetFiles(native, "*.swift")
                    .Where(path => Path.GetFileName(path) != replaced).Order(StringComparer.Ordinal)];
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                hash.AppendData(Encoding.UTF8.GetBytes(toolchain));
                hash.AppendData(Encoding.UTF8.GetBytes(name));
                foreach (var source in sources)
                {
                    hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(source)));
                    hash.AppendData(SHA256.HashData(File.ReadAllBytes(source)));
                }
                var cache = Path.Combine(root, "Tests", "obj", "MacOSObservation", Convert.ToHexStringLower(hash.GetHashAndReset()));
                var binary = Path.Combine(cache, name);
                if (!File.Exists(binary))
                {
                    Directory.CreateDirectory(cache);
                    var staging = Path.Combine(cache, Path.GetRandomFileName());
                    try
                    {
                        await Command("xcrun", ["swiftc", .. sources, "-module-name", name.Replace('-', '_'), "-o", staging]);
                        File.Move(staging, binary, overwrite: true);
                    }
                    finally { File.Delete(staging); }
                }
                var executable = Path.Combine(Path.GetDirectoryName(entry)!, name);
                File.Copy(binary, executable);
                return executable;
            }

            string Wrapper(string name, string body)
            {
                var path = Path.Combine(temp.FullName, name + ".sh");
                File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                return path;
            }

            long Number(string sql, string? storePath = null) => NumberOn(connection, sql, storePath);
            string Values(string sql) => ValuesOn(connection, sql);
        }
        finally { DirectoryPaths.DeleteTreeWithSegments(temp); }
    }

    static SqliteConnection Open(string store)
    {
        var layout = new Store(store);
        var path = layout.Segments("facts", "macos", layout.FactStreams("macos").Single()).Last().Path;
        var db = new SqliteConnection($"Data Source={path};Pooling=False");
        db.Open();
        return db;
    }

    static long NumberOn(SqliteConnection db, string sql, string? storePath = null)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        if (storePath is not null) command.Parameters.AddWithValue("$store", storePath);
        return (long)command.ExecuteScalar()!;
    }

    static string ValuesOn(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetString(0));
        return string.Join(",", values);
    }

    static void Execute(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    static Process Start(string executable, string[] arguments, bool redirect = false)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = redirect, RedirectStandardError = redirect };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    static async Task Command(string executable, string[] arguments)
    {
        using var process = Start(executable, arguments);
        await process.WaitForExitAsync();
        Check(process.ExitCode == 0, $"{executable} exited with code {process.ExitCode}");
    }

    static async Task<string> Output(string executable, string[] arguments)
    {
        using var process = Start(executable, arguments, redirect: true);
        var text = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Check(process.ExitCode == 0, $"{executable} exited with code {process.ExitCode}");
        return text.Trim();
    }
}
