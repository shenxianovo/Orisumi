using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Schemas;
using Orisumi.Collectors.Windows;
using Orisumi.Core;

internal static class WindowsObservationChecks
{
    internal static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-windows-check-");
        try
        {
            using var writer = new SegmentStreamWriter(temp.FullName, DesktopSchema.For("windows"), WindowsForeground.Collector.Identity);
            var source = new Fixture();
            var observe = new WindowsObservations(source, true, 300000, input: true);
            observe.InputRegistered(true);
            source.Report = observe.ReadStatus;
            var editor = source.Editor;
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = writer.CurrentPath, Pooling = false, Mode = SqliteOpenMode.ReadOnly
            }.ToString());
            db.Open();
            observe.Start();
            observe.Display(false);
            Save();
            var initial = Number("SELECT COUNT(*) FROM channel");
            observe.Reconcile(true);
            observe.Display(false);
            observe.Lock(false);
            observe.TimeZone();
            var unchanged = observe.Flush();
            Check(unchanged.Facts.Count == 0, "stationary snapshots emit no facts");
            unchanged.Commit(writer);

            source.Handle = 11;
            observe.Foreground(11);
            source.Handle = 10;
            observe.Foreground(10);
            source.Text = "B"; observe.Title(10);
            source.Text = "A"; observe.Title(10);
            source.Text = ""; observe.Title(10);
            source.Text = null; observe.Title(10); observe.Title(10);
            source.Text = "A"; observe.Title(10);
            observe.Title(11);
            source.Handle = 0; observe.Foreground(0);
            // Destroyed before it was read: the foreground has moved on to 11.
            source.Handle = 11; observe.Foreground(12);
            // The current foreground is destroyed too: no foreground window.
            source.Handle = 12; observe.Foreground(12);
            // Destroyed between the window check and the owner read, with no foreground left: unchanged.
            source.Live.Add(13); source.DiesBeforeOwner = 13; source.Handle = 0; observe.Foreground(13);
            source.Handle = 10; observe.Foreground(10);
            // Destroyed while its title is read: nothing is recorded until its destruction reads the foreground.
            source.Live.Remove(10); observe.Title(10);
            source.Handle = 11; observe.Destroyed(10);
            source.Live.Add(10);
            source.Handle = 10; observe.Foreground(10);
            source.Taskbar = false; observe.Applications();
            source.Taskbar = true; observe.Applications();
            source.Taskbar = null; observe.Applications();
            source.Taskbar = true;
            source.Editor = editor with { Elevated = true, Name = "different" }; observe.Applications();

            source.Idle = 300000; observe.Idle();
            source.Idle = 0; observe.Idle();
            source.Idle = null; observe.Idle(); observe.Idle();
            source.Idle = 0; observe.Idle();
            observe.Lock(true); observe.Lock(null); observe.Lock(false);
            observe.Display(true); observe.Display(false);
            source.Zone = new("Asia/Tokyo", "iana"); observe.TimeZone();
            source.Zone = null; observe.TimeZone();
            source.Zone = new("Asia/Shanghai", "iana"); observe.TimeZone();
            observe.Clock();
            Save();

            Check(Text("SELECT group_concat(v,',') FROM (SELECT process!='' AS v FROM focus WHERE process IS NOT NULL ORDER BY seq)") ==
                "1,1,1,0,1,0,1,1,1", "foreground A B A, empty and destroyed windows");
            Check(Number("SELECT count(*) FROM window WHERE hwnd=10") == 4 &&
                SegmentFolder.FoldLatest([writer.CurrentPath], "window").Count == 1, "each interval retires its previous focused window");
            Check(Number("""
                SELECT count(*) FROM focus a WHERE a.via='activated'
                  AND NOT EXISTS (SELECT 1 FROM focus b WHERE b.obs=a.obs AND b.via='focus_changed')
                  AND NOT EXISTS (SELECT 1 FROM window w WHERE w.obs=a.obs)
                """) == 0 && Number("SELECT count(*) FROM focus WHERE via='activated'") > 0,
                "a foreground change shares one observation across process, window and focus rows");
            Check(Number("SELECT count(*) FROM window WHERE title=''") == 1 && Number("SELECT count(*) FROM window WHERE unknown='title'") == 1,
                "unknown and empty titles differ");
            Check(Number("SELECT count(*) FROM process WHERE app_name='Editor' AND elevated=1") == 1 &&
                Number("SELECT launched_at FROM process WHERE key='one' AND launched_at IS NOT NULL") == DateTimeOffset.FromFileTime(123).ToUnixTimeMilliseconds(),
                "verified process identity and Unix launch time");
            Check(Number("SELECT count(*) FROM system WHERE afk_state IS NOT NULL OR instr(unknown,'afk_state')>0") == 5 &&
                Number("SELECT count(*) FROM clock") == 2, "idle, unavailable and clock transitions");
            Check(Number("SELECT count(*) FROM _coverage WHERE detail LIKE '%win32=5%'") == 2, "scoped native failures");

            observe.Key(0x11, 0x1d, false, true);   // Ctrl down
            observe.Key(0x43, 0x2e, false, true);   // C down
            observe.Key(0x43, 0x2e, false, true);   // auto-repeat while held
            observe.Key(0x43, 0x2e, false, false);  // C up
            observe.Key(0x11, 0x1d, false, false);  // Ctrl up
            observe.Key(0x11, 0x1d, true, true);    // right Ctrl (E0) is a different key from left Ctrl
            observe.Key(0x11, 0x1d, true, false);
            observe.Key(0xff, 0x2a, false, true);   // fake key around an E1 sequence
            observe.MouseButton(0, true, (10, 20));
            observe.MouseButton(0, false, (30, 40));
            observe.MouseButton(1, true, null);
            observe.MouseButton(4, false, null);
            source.Idle = 300000; observe.Idle();
            source.Idle = 5; observe.Activity();    // input while idle reads activity at once
            observe.Key(0x41, 0x1e, false, true);   // A, still held when observation is interrupted below
            Save();
            Check(Number("SELECT COUNT(*) FROM key_press") == 3 &&
                Number("SELECT mods FROM key_press WHERE code=0x43") == 2 &&
                Number("SELECT COUNT(*) FROM key_press WHERE code=0x43 AND held_ms >= 0") == 1 &&
                Number("SELECT COUNT(*) FROM key_press WHERE code=0x11 AND is_extended=1 AND mods=0") == 1,
                "one row per press with modifiers held at press; repeats and fake keys are not presses");
            Check(Number("SELECT count(*) FROM mouse_press WHERE button=0 AND x=10 AND y=20 AND up_x=30 AND up_y=40 AND held_ms>=0") == 1,
                "mouse release folds into the press");

            // Left Ctrl's release never reaches Raw Input, as under an elevated foreground window; the system key state shows
            // it up while right Ctrl stays held.
            observe.Key(0x11, 0x1d, true, true);
            observe.Key(0x11, 0x1d, false, true);
            source.Up.Add(0xa2);
            observe.Reconcile(false);
            observe.Key(0x42, 0x30, false, true);   // B, pressed between the two checks: Ctrl still counts as held
            observe.Reconcile(false);
            observe.Key(0x42, 0x30, false, false);
            observe.Key(0x44, 0x20, false, true);   // D, after Ctrl ended
            observe.Key(0x44, 0x20, false, false);
            observe.Key(0x11, 0x1d, false, true);   // a later Ctrl press is its own row
            observe.Reconcile(false);
            observe.Key(0x11, 0x1d, false, false);  // released before the second check
            observe.Key(0x11, 0x1d, true, false);
            source.Up.Clear();
            Save();
            Check(Number("SELECT COUNT(*) FROM key_press WHERE code=0x11 AND is_extended=0 AND held_ms IS NULL") == 1 &&
                Number("SELECT COUNT(*) FROM key_press WHERE code=0x11 AND is_extended=0 AND held_ms IS NOT NULL") == 2 &&
                Number("SELECT mods FROM key_press WHERE code=0x42") == 2 &&
                Number("SELECT COUNT(*) FROM key_press WHERE code=0x11 AND is_extended=1 AND held_ms IS NULL") == 0 &&
                Number("SELECT mods FROM key_press WHERE code=0x44") == 2,
                "a held key the system reports up on two checks ends without a release; one check or a seen release does not end it");

            observe.Sleep(true); observe.Sleep(true);
            observe.SessionChanged(false);
            observe.Sleep(false); observe.Sleep(false);
            observe.Reconcile(true); observe.Clock(); observe.TimeZone();
            Save();
            var before = Number("SELECT count(*) FROM focus WHERE process IS NOT NULL");
            Check(SegmentFolder.FoldLatest([writer.CurrentPath], "window").Count == 0, "interruption retires focus");
            Check(Number("""
                SELECT count(*) FROM window w WHERE w.via='interrupted' AND w.op='gone'
                  AND EXISTS (SELECT 1 FROM focus f WHERE f.obs=w.obs AND f.via='interrupted')
                """) > 0 && Number("""
                SELECT count(*) FROM window w WHERE w.via='interrupted' AND w.op='gone'
                  AND NOT EXISTS (SELECT 1 FROM focus f WHERE f.obs=w.obs AND f.via='interrupted')
                """) == 0, "an interruption retires the window and clears focus in one observation");
            observe.SessionChanged(true);
            Save();
            Check(Number("SELECT count(*) FROM focus WHERE process IS NOT NULL") == before + 1 &&
                Number("SELECT count(*) FROM clock") == 3, "nested interruptions restore fresh initial values once");
            Check(SegmentFolder.FoldLatest([writer.CurrentPath], "process").Values
                .Any(p => Equals(p.Values.GetValueOrDefault("app_name"), "Editor") && p.Values.ContainsKey("pid") && p.Values.ContainsKey("launched_at")),
                "resumed processes retain full identity after sleep/session interruption");
            Check(Number("SELECT count(*) FROM key_press WHERE code=0x41 AND held_ms IS NULL") == 1 &&
                Number("SELECT count(*) FROM mouse_press WHERE button=1 AND x IS NULL AND held_ms IS NULL") == 1 &&
                Number("SELECT count(*) FROM channel WHERE name='input' AND available=1") == 2, "interruption flushes held input");
            Check(Number("SELECT count(*) FROM channel") > initial, "channel transitions persisted");
            observe.ReadProcessStatus(10, "QueryFullProcessImageName", 5);
            source.WithEditor = false; observe.Applications(); observe.Applications(); Save();
            Check(Number("SELECT COUNT(*) FROM process WHERE op='gone' AND via='disappeared' AND key='one'") == 1, "process exit recorded once");
            source.WithEditor = true;
            source.Editor = editor with { Id = "three", Created = 999 };
            observe.Applications(); Save();
            Check(Number("SELECT COUNT(DISTINCT key) FROM process WHERE pid=10") == 2, "PID reuse starts another process instance");

            observe.ReadProcessStatus(10, "QueryFullProcessImageName", 5);
            Save();
            Check(Number("SELECT COUNT(*) FROM _coverage WHERE detail='QueryFullProcessImageName pid=10: win32=5'") == 2,
                "a new process reusing a PID reports its own access failure");

            var confirmation = Number("SELECT confirmed_until_at FROM _runs");
            var invalid = new Batch(confirmation + 1000, [
                r => r.WriteState("system", "", "set", 1, "rollback-marker"),
                r => r.WriteEvent("clock", 2, new Dictionary<string, object?>())
            ]);
            try { invalid.Commit(writer); throw new Exception("expected batch failure"); }
            catch (SqliteException) { }
            Check(Number("SELECT count(*) FROM system WHERE via='rollback-marker'") == 0 &&
                Number("SELECT confirmed_until_at FROM _runs") == confirmation, "batch rollback preserves confirmation");

            using (var desktop = new DesktopSource { ProcessStatus = observe.ReadProcessStatus, ForgetFailures = observe.ForgetProcessFailures })
            {
                desktop.Report(701, "OpenProcess", 5);
                desktop.ForgetAbsentProcesses([], foreground: 701);
                desktop.Report(701, "OpenProcess", 5);
                Save();
                Check(Number("SELECT COUNT(*) FROM _coverage WHERE detail='OpenProcess pid=701: win32=5'") == 1,
                    "a foreground PID outside the taskbar retains its continuous failure");
                desktop.ForgetAbsentProcesses([], foreground: 0);
                desktop.Report(701, "OpenProcess", 5);
                Save();
                Check(Number("SELECT COUNT(*) FROM _coverage WHERE detail='OpenProcess pid=701: win32=5'") == 2,
                    "a PID absent from both observations can report a new failure");
            }
            foreach (var method in typeof(Native).GetMethods(BindingFlags.Static | BindingFlags.NonPublic))
            {
                if (method.GetCustomAttribute<LibraryImportAttribute>() is not { } import) continue;
                var entry = import.EntryPoint ?? method.Name;
                var library = NativeLibrary.Load(import.LibraryName, typeof(Native).Assembly, DllImportSearchPath.System32);
                try { Check(NativeLibrary.TryGetExport(library, entry, out _), $"{import.LibraryName} exports {entry}"); }
                finally { NativeLibrary.Free(library); }
            }
            using var real = new DesktopSource();
            var first = real.MonotonicNanoseconds();
            Check(first > 0 && real.MonotonicNanoseconds() >= first, "QueryInterruptTime is monotonic");
            Check(real.TimeZone() is { Id.Length: > 0 }, "machine time zone readable");
            var sessionPid = (uint)Environment.ProcessId;
            var reads = new List<(string Operation, int Error)>();
            real.ReadStatus = (_, operation, error) => reads.Add((operation, error));
            var chain = real.ProcessChain("audio_output", sessionPid, null);
            Check(chain[0].Pid == sessionPid && reads.Contains(($"NtQueryInformationProcess pid={sessionPid}", 0)) &&
                reads.All(read => read.Operation.EndsWith($" pid={sessionPid}", StringComparison.Ordinal)),
                "only the session process reports read status during attribution");
            reads.Clear();
            real.ProcessChain("audio_output", uint.MaxValue, null);
            Check(reads is [{ Operation: "OpenProcess pid=4294967295", Error: not 0 }], "failure to open the session process is reported");
            CheckConsentRegistry(observe.Broken);
            Save();
            Check(Text("""
                SELECT group_concat(json_extract(detail,'$.path'),',' ORDER BY seq) FROM _coverage
                WHERE mode='drift' AND evidence='schema_broken'
                """) == "consent_store,consent_entry.type", "consent diagnostics share the observation batch and deduplicate");
            writer.Stop();
            CheckMedia(Path.Combine(temp.FullName, "media"));
            CheckMediaBoundaries(Path.Combine(temp.FullName, "media-boundaries"));
            CheckWasapiLifetimes();
            foreach (var path in Directory.EnumerateFiles(temp.FullName, "*.sqlite", SearchOption.AllDirectories))
            {
                var result = SegmentChecker.Check(path);
                Check(result.Valid, string.Join(", ", result.Errors));
            }
            Console.WriteLine("PASS: Windows desktop observations, media sessions and attribution, camera and access snapshots, interruptions, segment integrity and batch rollback");

            void Save() => observe.Flush().Commit(writer);
            object? Scalar(string sql) { using var c = db.CreateCommand(); c.CommandText = sql; return c.ExecuteScalar(); }
            long Number(string sql) => (long)Scalar(sql)!;
            string Text(string sql) => (string)Scalar(sql)!;
        }
        finally { DirectoryPaths.DeleteTreeWithSegments(temp); }
    }

    static void CheckMedia(string store)
    {
        var source = new Fixture { WithEditor = false, Handle = 0 };
        var media = new MediaFixture();
        using var writer = new SegmentStreamWriter(store, DesktopSchema.For("windows"), WindowsForeground.Collector.Identity);
        using var db = new SqliteConnection($"Data Source={writer.CurrentPath};Pooling=False");
        db.Open();
        var observe = new WindowsObservations(source, false, 300000, media: media, options: new(true, true, true));
        media.Report = observe.ReadStatus;
        observe.Start(); Save();
        Check(Count("SELECT count(*) FROM audio_session WHERE direction IS NOT NULL") == 4 &&
            Count("SELECT count(DISTINCT endpoint) FROM audio_session WHERE pid=20") == 2 &&
            Count($"SELECT count(*) FROM audio_session WHERE pid=20 AND launched_at={DateTimeOffset.FromFileTime(200).ToUnixTimeMilliseconds()} AND elevated=0") == 2,
            "audio identity is per endpoint/session and preserves client launch time and elevation");
        Check(Count("SELECT count(*) FROM capability_access WHERE in_use=1 AND cleared='stopped_ft'") == 1 &&
            Count("SELECT count(*) FROM capability_access WHERE in_use=0 AND stopped_ft=99") == 1, "Windows FILETIME and clear semantics");
        observe.Reconcile(true);
        Check(observe.Flush().Facts.Count == 0, "stationary media sample writes nothing");
        source.WithEditor = true; observe.Applications(); Save();
        Check(Count("SELECT count(*) FROM audio_session WHERE via='link' AND process='one' AND endpoint IS NULL") == 2, "late attribution is a sparse patch");
        media.Output[0] = media.Output[0] with { Running = null };
        observe.RefreshMedia("audio_output"); Save();
        Check(Count("SELECT count(*) FROM audio_session WHERE unknown='output_active'") == 1 &&
            Count("SELECT count(*) FROM _coverage WHERE scope='audio_output' AND detail LIKE '%GetState%5'") == 1, "unreadable session state");
        var removed = media.Output[0];
        media.Output.RemoveAt(0); observe.RefreshMedia("audio_output");
        media.Output.Add(removed); observe.RefreshMedia("audio_output");
        media.Devices.Clear(); observe.RefreshMedia("camera");
        media.Devices.Add(new("INTERFACE", "instance", "Camera")); observe.RefreshMedia("camera");
        media.AccessList[0] = media.AccessList[0] with { Values = new(100, 150) };
        observe.RefreshMedia("microphone_access");
        media.AccessList[0] = media.AccessList[0] with { Values = new(200, 0) };
        observe.RefreshMedia("microphone_access");
        media.AccessList.Clear(); observe.RefreshMedia("microphone_access"); Save();
        Check(Count("SELECT count(DISTINCT key) FROM audio_session WHERE endpoint='speakers' AND session_instance='instance'") == 2,
            "returning WASAPI instance gets a fresh key");
        Check(Count("SELECT count(*) FROM camera WHERE key='INTERFACE' AND op='gone'") == 1 &&
            Count("SELECT count(DISTINCT key) FROM camera") == 1, "device identity survives case change");
        Check(Count("SELECT count(*) FROM capability_access WHERE key='microphone/nonpkg/C:#APP.EXE' AND op='gone'") == 1 &&
            Count("SELECT count(*) FROM capability_access WHERE stopped_ft=150") == 1, "capability stop and removal");
        void Save() => observe.Flush().Commit(writer);
        long Count(string sql) { using var cmd = db.CreateCommand(); return (long)cmd.Scalar(sql)!; }

        List<nint> released = [], retained = [], tickets = [];
        var inbox = new SessionInbox(t => { tickets.Add(t); return t != 3; }, retained.Add, released.Add);
        inbox.Post(11); inbox.Post(12); inbox.Post(13);
        Check(inbox.Take(tickets[0]).Pointer == 11 && inbox.Take(tickets[0]).Pointer == 0, "loop takes ownership exactly once");
        inbox.Close(); inbox.Post(14);
        Check(inbox.Take(tickets[1]).Pointer == 0 && retained.SequenceEqual([11,12,13]) && released.SequenceEqual([13,12]),
            "failed post and pending reference released, late callback cannot post after close");
    }

    static void CheckMediaBoundaries(string store)
    {
        var source = new Fixture { WithEditor = false, Handle = 0 };
        var media = new MediaFixture();
        using var writer = new SegmentStreamWriter(store, DesktopSchema.For("windows"), WindowsForeground.Collector.Identity);
        using var db = new SqliteConnection($"Data Source={writer.CurrentPath};Pooling=False");
        db.Open();
        media.Devices[0] = media.Devices[0] with { Interface = "intérface" };
        media.AccessList[0] = media.AccessList[0] with { Key = new(false, "C:#média.exe") };
        var observe = new WindowsObservations(source, false, 300000, media: media, options: new(true, true, true));
        var errors = new List<string>();
        observe.Start(); Save();
        const string channels = "('microphone','microphone_access','audio_output','camera','camera_access')";
        Expect(Count($"SELECT count(*) FROM channel WHERE name IN {channels} AND available=1") == 5, "five available media channels");

        var appKey = media.AccessList[0];
        media.HiddenEntry = appKey;
        media.AccessList.Clear();
        observe.RefreshMedia("microphone_access"); Save();
        Expect(Count("SELECT count(*) FROM capability_access WHERE op='gone'") == 0, "name lookup confirms an entry skipped by enumeration");
        media.HiddenEntry = null;
        media.AccessList.Add(appKey with { Key = new(false, appKey.Key.Name.ToUpperInvariant()) });
        observe.RefreshMedia("microphone_access"); Save();
        Expect(Count("SELECT count(*) FROM capability_access") == 2, "case-only entry change emits no row");
        observe.Sleep(true);
        media.Devices[0] = media.Devices[0] with { Interface = "INTÉRFACE" };
        observe.Sleep(false); Save();
        Expect(Count("SELECT count(DISTINCT key) FROM camera") == 1 && Count("SELECT count(DISTINCT key) FROM capability_access") == 2,
            "durable identities survive case changes across segments");

        var firstSeen = DateTime.UtcNow.AddMinutes(-3).ToFileTimeUtc();
        var late = media.Output[0] with { Handle = "reused-pid", Pid = 50, FirstObservedFiletime = firstSeen };
        media.Output.Add(late);
        media.Output[0] = media.Output[0] with { EndpointName = "Renamed" };
        media.Output[^1] = late with { EndpointName = "Renamed" };
        observe.RefreshMedia("audio_output");
        media.LateProcess = new("", 50, firstSeen + TimeSpan.TicksPerSecond, "C:\\Editor.exe", "", "Reused PID", false);
        observe.RefreshMedia("audio_output"); Save();
        Expect(Count("SELECT count(*) FROM audio_session WHERE pid=50 AND executable_path IS NULL AND process=''") == 1,
            "late metadata for a younger process cannot fill a session identity");
        Expect(Count("SELECT count(*) FROM audio_session WHERE endpoint='speakers' AND pid=20 AND endpoint_name='Speakers'") == 2 &&
            Count("SELECT count(*) FROM audio_session WHERE pid=50 AND endpoint_name='Renamed'") == 1, "only newly observed sessions acquire a changed endpoint name");

        media.Output.RemoveAll(s => s.Endpoint == "speakers" && s.Pid == 20);
        observe.RefreshMedia("audio_output");
        source.WithEditor = true;
        observe.Applications(); Save();
        Expect(Count("SELECT count(*) FROM audio_session WHERE via='link' AND key IN (SELECT key FROM audio_session WHERE endpoint='speakers')") == 0,
            "ended and interrupted sessions leave pending attribution");
        Expect(Count("SELECT count(*) FROM audio_session WHERE via='link' AND key IN (SELECT key FROM audio_session WHERE endpoint='hdmi')") == 1,
            "only the current observation segment can be linked later");

        // Incomplete initial access, followed by a readable key in the same segment.
        observe.Sleep(true);
        media.AccessIncomplete = true;
        media.AccessList[0] = appKey with { Values = default };
        observe.Sleep(false); Save();
        media.AccessIncomplete = false;
        media.AccessList[0] = appKey;
        observe.RefreshMedia("microphone_access"); Save();
        Expect(Count("""
            SELECT count(*) FROM capability_access
            WHERE capability='microphone' AND via='snapshot'
            """) == 3, "a recovered unreadable initial entry is a snapshot");

        // Unicode case folding consistency (Greek sigma σ / Σ).
        media.AccessList.Clear();
        media.AccessList.Add(new(new(false, "C:#σ.exe"), new(500, 0)));
        observe.RefreshMedia("microphone_access"); Save();
        media.AccessList[0] = new(new(false, "C:#Σ.EXE"), new(500, 0));
        observe.RefreshMedia("microphone_access"); Save();
        Expect(Count("SELECT count(*) FROM capability_access WHERE key LIKE 'microphone/nonpkg/C:#%.EXE' AND started_ft=500") == 1,
            "Unicode case-only entry change matches canonical key without duplicate row");

        // Sleep while in_use=1, wake with empty access list, and roll over: carried state must not leak stale capability_access.
        observe.Sleep(true);
        media.AccessList.Clear();
        observe.Sleep(false); Save();
        db.Close();
        writer.Dispose();
        var nextMonth = DateTimeOffset.UtcNow.AddMonths(2).ToUnixTimeMilliseconds();
        using (var rollover = new SegmentStreamWriter(store, DesktopSchema.For("windows"), WindowsForeground.Collector.Identity, clockUtcMs: () => nextMonth))
        {
            rollover.Run(r => 0, observedThrough: nextMonth);
            Expect(!SegmentFolder.FoldLatest([rollover.CurrentPath], "capability_access").Keys.Any(k => k.StartsWith("microphone/", StringComparison.Ordinal)),
                "sleep with empty wake list retires microphone capability_access across rollover");
        }

        Check(errors.Count == 0, string.Join(Environment.NewLine, errors));
        void Expect(bool value, string description) { if (!value) errors.Add(description); }
        void Save() => observe.Flush().Commit(writer);
        long Count(string sql) { using var cmd = db.CreateCommand(); return (long)cmd.Scalar(sql)!; }
    }

    static void CheckConsentRegistry(Action<string> broken)
    {
        // Isolated volatile subtree. It has the ConsentStore value layout and never uses the system's ConsentStore.
        var store = @"Software\Orisumi-RegistryCheck-" + Guid.NewGuid().ToString("N");
        using var root = Registry.CurrentUser.CreateSubKey(store, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
        using var mic = root.CreateSubKey("microphone", RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
        using var app = mic.CreateSubKey("App", RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
        var failures = new List<string>();
        var paths = new List<string>();
        void Broken(string path) { paths.Add(path); broken(path); }
        try
        {
            using (var missingCapability = new ConsentSource("webcam", () => { }, (_, _, _) => { }, Broken, store))
                Expect(missingCapability.Read() is { Complete: true, Items: [] } && paths.Count == 0,
                    "absent capability is not a missing store");
            using (var missingStore = new ConsentSource("webcam", () => { }, (_, _, _) => { }, Broken, store + @"\Absent"))
                Expect(missingStore.Read() is { Complete: true, Items: [] } && paths is ["consent_store"],
                    "absent store reports a broken schema");
            paths.Clear();
            SetPair(100, 150);
            bool change = true;
            using (var reader = new ConsentSource("microphone", () => { }, (_, api, error) =>
            {
                // Change the key immediately after the first successful value read. Two single reads
                // would combine the earlier start with the later stop, a pair that never existed.
                if (change && error == 0 && (api.StartsWith("RegQueryMultipleValuesW") || api.StartsWith("RegGetValueW")))
                {
                    change = false;
                    SetPair(200, 0);
                }
            }, Broken, store))
            {
                Expect(reader.Read().Items is [{ Values: { Start: 100, Stop: 150 } }] && !change &&
                    reader.Read().Items is [{ Values: { Start: 200, Stop: 0 } }], "atomic registry timestamp pair");
                app.DeleteValue("LastUsedTimeStop");
                Expect(reader.ByName(new(true, "app"), out var complete) is { Values: { Start: 200, Stop: null } } && complete,
                    "missing stop retains the established start");
                app.DeleteValue("LastUsedTimeStart");
                Expect(reader.ByName(new(true, "APP"), out complete) == null && complete, "missing start confirms removal");
                SetPair(200, 0);

                using var securityKey = mic.OpenSubKey("App", RegistryKeyPermissionCheck.ReadWriteSubTree,
                    RegistryRights.ReadPermissions | RegistryRights.ChangePermissions)!;
                var security = securityKey.GetAccessControl();
                using var user = WindowsIdentity.GetCurrent();
                var deny = new RegistryAccessRule(user.User!, RegistryRights.QueryValues, AccessControlType.Deny);
                security.AddAccessRule(deny);
                securityKey.SetAccessControl(security);
                try
                {
                    var denied = reader.Read();
                    Expect(!denied.Complete && denied.Items is [{ Values.Start: null }], "an enumerated inaccessible key makes the list incomplete");
                }
                finally { security.RemoveAccessRuleSpecific(deny); securityKey.SetAccessControl(security); }
                Expect(reader.Read() is { Complete: true, Items: [{ Values.Start: 200 }] }, "key is readable after access returns");
                Expect(paths.Count == 0, "missing values and access denial are not schema failures");
                app.SetValue("LastUsedTimeStop", 1, RegistryValueKind.DWord);
                Expect(reader.Read() is { Complete: true, Items: [{ Values: { Start: 200, Stop: null } }] } &&
                    paths is ["consent_entry.type"], "a malformed stop preserves the valid start");
                paths.Clear();
                app.DeleteValue("LastUsedTimeStart");
                Expect(reader.ByName(new(true, "App"), out complete) == null && complete && paths is ["consent_entry.type"],
                    "a malformed stop is detected even when the start is absent");
                paths.Clear();
                app.SetValue("LastUsedTimeStart", new byte[32], RegistryValueKind.Binary);
                app.SetValue("LastUsedTimeStop", 0L, RegistryValueKind.QWord);
                Expect(!reader.Read().Complete && paths is ["consent_entry.type"], "oversized values retain read failure handling");
                SetPair(200, 0);
            }
            using var fired = new AutoResetEvent(false);
            // Wake signals the test, deliberately delivering no window message.
            using var watch = new ConsentSource("microphone", () => fired.Set(), (_, _, _) => { }, Broken, store);
            watch.Read();
            SetPair(300, 0);
            Expect(fired.WaitOne(3000), "first one-shot wait fired");
            watch.Read(); // timer reconciliation after lost post
            SetPair(400, 0);
            Expect(fired.WaitOne(3000), "timer re-arms a spent wait after a lost post");
            Check(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }
        finally
        {
            mic.DeleteSubKey("App");
            root.DeleteSubKey("microphone");
            Registry.CurrentUser.DeleteSubKey(store);
        }
        void SetPair(long start, long stop)
        {
            app.SetValue("LastUsedTimeStart", start, RegistryValueKind.QWord);
            app.SetValue("LastUsedTimeStop", stop, RegistryValueKind.QWord);
        }
        void Expect(bool ok, string message) { if (!ok) failures.Add(message); }
    }

    static void CheckWasapiLifetimes()
    {
        const int failed = unchecked((int)0x80004005), invalidated = unchecked((int)0x88890004);
        var errors = new List<string>();
        using var hw = new AudioHardwareFixture();
        var speaker = hw.Endpoint("speaker", "Before");
        var other = hw.Endpoint("hdmi", "HDMI");
        hw.Read(); // establish the notification registrations
        var shortSession = hw.Session(speaker, "short");
        hw.Created(speaker, shortSession); // the window has not processed the posted reference yet
        var active = hw.Read().Items.Single();
        shortSession.State = 2;
        var ended = hw.Read().Items.Single();
        Expect(ended.Ended && ended.Handle == active.Handle && hw.Deliver().Count == 0, "delayed creation cannot replay a retired lifetime");
        AudioHardwareFixture.Sessions(speaker).Clear();
        var latePost = hw.Session(speaker, "late-post");
        hw.Read();
        hw.Created(speaker, latePost);
        latePost.State = 2;
        hw.Read();
        Expect(hw.Deliver().Count == 0, "retirement releases a reference queued after the last active enumeration");
        AudioHardwareFixture.Sessions(speaker).Clear();
        var listed = hw.Session(speaker, "two-wrappers");
        var notified = hw.Session(speaker, "two-wrappers", listed: false);
        hw.Created(speaker, notified);
        hw.Read();
        listed.State = notified.State = 2;
        hw.Read();
        Expect(hw.Deliver().Count == 0, "two controls for the same observed live instance cannot replay its creation");
        AudioHardwareFixture.Sessions(speaker).Clear();
        var onlyCallback = hw.Session(speaker, "only-callback", listed: false);
        onlyCallback.State = 2;
        hw.Created(speaker, onlyCallback);
        Expect(hw.Deliver() is [{ Ended: true, Instance: "only-callback", Pid: 20 }], "an expired callback-only session is still observed");

        var oldControl = hw.Session(speaker, "shared");
        var old = hw.Read().Items.Single();
        oldControl.State = 2;
        AudioHardwareFixture.Sessions(speaker).Clear();
        speaker.Properties!.Name = "After";
        var replacement = hw.Session(speaker, "shared");
        // The observer still holds the old control. Only a single enumeration sees the replacement.
        var overlap = hw.Read().Items;
        var current = overlap.Single(s => !s.Ended);
        Expect(overlap.Count == 2 && overlap[0] is { Ended: true } && overlap[0].Handle == old.Handle &&
            current.Instance == old.Instance && current.Handle != old.Handle, "held Expired control replaced under an identical WASAPI identifier");
        Expect(old.EndpointName == "Before" && current.EndpointName == "After", "new sessions read the renamed endpoint");
        replacement.State = 2;
        AudioHardwareFixture.Sessions(speaker).Clear();
        var next = hw.Session(speaker, "shared");
        hw.Created(speaker, next);
        var creation = hw.Deliver();
        Expect(creation.Count == 2 && creation[0].Handle == current.Handle && creation[0].Ended &&
            creation[1].Handle != current.Handle && !creation[1].Ended, "creation callback also replaces the held expired control");
        current = creation.Last();
        hw.Disconnect(next);
        var delayedDisconnect = hw.Messages.Peek();
        // GetState can already return Active by the time the loop processes the disconnect.
        var disconnected = hw.Deliver();
        Expect(disconnected.Any(s => s.Handle == current.Handle && s.Ended), "disconnect ends the exact session even after reopen");
        var reopened = hw.Read().Items.Single();
        Expect(reopened.Handle != current.Handle, "reopened stream gets a fresh lifetime");
        hw.Messages.Enqueue(delayedDisconnect);
        Expect(hw.Deliver().Count == 0, "late disconnect for a retired handle leaves the replacement alone");

        AudioHardwareFixture.Sessions(speaker).Clear();
        other.Result!.Error = failed;
        var partial = hw.Read();
        Expect(!partial.Complete && partial.Items.Any(s => s.Handle == reopened.Handle && s.Ended),
            "one endpoint confirms removal while another endpoint fails enumeration");
        other.Result.Error = 0;
        var a = hw.Session(speaker, "A");
        hw.Session(speaker, "B");
        a.PidError = failed;
        hw.Status.Clear();
        hw.Read(); hw.Read();
        var outstanding = new HashSet<string>();
        int reported = 0;
        foreach (var (op, error) in hw.Status.Where(s => s.Api.Contains("GetProcessId")))
        {
            if (error == 0) outstanding.Remove(op);
            else if (outstanding.Add(op)) reported++;
        }
        Expect(reported == 1, "B's successful PID read does not clear A's continuing failure");
        var metadataReads = a.MetadataReads;
        hw.Status.Clear();
        a.Error = invalidated;
        var invalid = hw.Read().Items;
        Expect(invalid.Any(s => s.Instance == "A" && s.Ended) && a.MetadataReads == metadataReads &&
            !hw.Status.Any(status => status.Error == invalidated), "invalidated GetState ends immediately and quietly");
        Check(errors.Count == 0, string.Join(Environment.NewLine, errors));
        void Expect(bool ok, string message) { if (!ok) errors.Add(message); }
    }

    // Fake COM objects implement just the Windows SDK vtable slots used by WasapiSource.
    // Notifications go through the actual COM sinks and are delivered separately from enumeration.

    sealed unsafe class AudioHardwareFixture : IDisposable
    {
        internal sealed class Node
        {
            internal nint Pointer, Sink;
            internal int References = 1, Error, State = 1, Pid = 20, MetadataReads, PidError;
            internal string Name = "";
            internal Node? Result, Properties;
            internal List<Node> Items = [];
            internal GCHandle Self;
        }
        private readonly List<Node> objects = [];
        private readonly Node enumerator, devices;
        internal readonly Queue<(uint Message, nuint Endpoint, nint Data)> Messages = new();
        internal readonly List<(string Api, int Error)> Status = [];
        internal readonly WasapiSource Source;
        internal AudioHardwareFixture()
        {
            devices = List();
            enumerator = New();
            enumerator.Result = devices;
            Slots(enumerator)[3] = (nint)(delegate* unmanaged<nint,int,uint,nint*,int>)&EnumEndpoints;
            Slots(enumerator)[6] = Slots(enumerator)[7] = RegisterPointer;
            Source = new((msg, token, data) => { Messages.Enqueue((msg, token, data)); return true; },
                (_, api, error) => Status.Add((api, error)),
                (out nint p) => { p = Borrow(enumerator); return 0; });
        }
        internal Node Endpoint(string id, string name)
        {
            var device = New();
            devices.Items.Add(device);
            device.Name = id;
            device.Properties = New();
            device.Properties.Name = name;
            Slots(device.Properties)[5] = (nint)(delegate* unmanaged<nint,nint,byte*,int>)&Property;
            var manager = New();
            device.Result = manager;
            manager.Result = List();
            Slots(device)[3] = (nint)(delegate* unmanaged<nint,nint,uint,nint,nint*,int>)&Activate;
            Slots(device)[4] = (nint)(delegate* unmanaged<nint,int,nint*,int>)&Properties;
            Slots(device)[5] = TextPointer;
            Slots(manager)[5] = (nint)(delegate* unmanaged<nint,nint*,int>)&Result;
            Slots(manager)[6] = Slots(manager)[7] = RegisterPointer;
            return device;
        }
        internal Node Session(Node endpoint, string instance, bool listed = true)
        {
            var s = New();
            s.Name = instance;
            if (listed) Sessions(endpoint).Add(s);
            Slots(s)[3] = (nint)(delegate* unmanaged<nint,int*,int>)&State;
            Slots(s)[10] = Slots(s)[11] = RegisterPointer;
            Slots(s)[12] = Slots(s)[13] = TextPointer;
            Slots(s)[14] = (nint)(delegate* unmanaged<nint,int*,int>)&Pid;
            Slots(s)[15] = (nint)(delegate* unmanaged<nint,int>)&NotSystem;
            return s;
        }
        internal static List<Node> Sessions(Node endpoint) => endpoint.Result!.Result!.Items;
        internal void Created(Node endpoint, Node session)
        {
            var sink = endpoint.Result!.Sink;
            ((delegate* unmanaged<nint,nint,int>)(*(nint**)sink)[3])(sink, session.Pointer);
        }
        internal void Disconnect(Node session)
        {
            var sink = session.Sink;
            ((delegate* unmanaged<nint,int,int>)(*(nint**)sink)[9])(sink, 0);
        }
        internal List<AudioSample> Deliver()
        {
            var result = new List<AudioSample>();
            while (Messages.TryDequeue(out var msg))
            {
                if (msg.Message == MediaSource.AudioCreated) Source.Created(msg.Endpoint, msg.Data, (_, s) => result.Add(s));
                else if (msg.Message == MediaSource.AudioDisconnected) Source.Disconnected(msg.Endpoint, msg.Data, (_, s) => result.Add(s));
                else if (msg.Message == MediaSource.AudioChanged) result.AddRange(Source.Read("audio_output").Items);
            }
            return result;
        }
        internal MediaRead<AudioSample> Read() => Source.Read("audio_output");

        private static nint* Slots(Node n) => *(nint**)n.Pointer;
        private static Node From(nint p) => (Node)GCHandle.FromIntPtr(((nint*)p)[1]).Target!;
        private static nint Borrow(Node n) { n.References++; return n.Pointer; }
        private static nint RegisterPointer => (nint)(delegate* unmanaged<nint,nint,int>)&Register;
        private static nint TextPointer => (nint)(delegate* unmanaged<nint,nint*,int>)&TextValue;
        private Node New()
        {
            var n = new Node { Pointer = (nint)NativeMemory.AllocZeroed(2, (nuint)sizeof(nint)) };
            n.Self = GCHandle.Alloc(n);
            ((nint*)n.Pointer)[1] = GCHandle.ToIntPtr(n.Self);
            *(nint**)n.Pointer = (nint*)NativeMemory.AllocZeroed(16, (nuint)sizeof(nint));
            Slots(n)[0] = (nint)(delegate* unmanaged<nint,nint,nint*,int>)&Query;
            Slots(n)[1] = (nint)(delegate* unmanaged<nint,uint>)&Retain;
            Slots(n)[2] = (nint)(delegate* unmanaged<nint,uint>)&Release;
            objects.Add(n);
            return n;
        }
        private Node List()
        {
            var n = New();
            Slots(n)[3] = (nint)(delegate* unmanaged<nint,int*,int>)&Count;
            Slots(n)[4] = (nint)(delegate* unmanaged<nint,int,nint*,int>)&Item;
            return n;
        }
        [UnmanagedCallersOnly] private static int Query(nint p, nint iid, nint* value) { *value = Borrow(From(p)); return 0; }
        [UnmanagedCallersOnly] private static uint Retain(nint p) => (uint)++From(p).References;
        [UnmanagedCallersOnly] private static uint Release(nint p) => (uint)--From(p).References;
        [UnmanagedCallersOnly] private static int EnumEndpoints(nint p, int flow, uint active, nint* value) { *value = Borrow(From(p).Result!); return 0; }
        [UnmanagedCallersOnly] private static int Activate(nint p, nint iid, uint ctx, nint args, nint* value) { *value = Borrow(From(p).Result!); return 0; }
        [UnmanagedCallersOnly] private static int Properties(nint p, int mode, nint* value) { *value = Borrow(From(p).Properties!); return 0; }
        [UnmanagedCallersOnly] private static int Property(nint p, nint key, byte* variant)
        {
            *(ushort*)variant = 31;
            *(nint*)(variant + 8) = Marshal.StringToCoTaskMemUni(From(p).Name);
            return 0;
        }
        [UnmanagedCallersOnly] private static int Result(nint p, nint* value)
        {
            if (From(p).Error != 0) return From(p).Error;
            *value = Borrow(From(p).Result!); return 0;
        }
        [UnmanagedCallersOnly] private static int Count(nint p, int* count) { *count = From(p).Items.Count; return 0; }
        [UnmanagedCallersOnly] private static int Item(nint p, int index, nint* value) { *value = Borrow(From(p).Items[index]); return 0; }
        [UnmanagedCallersOnly] private static int TextValue(nint p, nint* value)
        {
            *value = Marshal.StringToCoTaskMemUni(From(p).Name); return 0;
        }
        [UnmanagedCallersOnly] private static int Register(nint p, nint sink) { From(p).Sink = sink; return 0; }
        [UnmanagedCallersOnly] private static int State(nint p, int* state) { *state = From(p).State; return From(p).Error; }
        [UnmanagedCallersOnly] private static int Pid(nint p, int* pid) { var n = From(p); n.MetadataReads++; *pid = n.Pid; return n.PidError; }
        [UnmanagedCallersOnly] private static int NotSystem(nint p) => 1;
        public void Dispose()
        {
            Source.Dispose();
            foreach (var n in objects)
            {
                if (n.References != 1) throw new Exception($"unbalanced WASAPI fixture references: {n.Name} ({n.References})");
                NativeMemory.Free(Slots(n)); NativeMemory.Free((void*)n.Pointer); n.Self.Free();
            }
        }
    }

    sealed class MediaFixture : IMediaSource
    {
        internal int Starts, Stops;
        internal AccessSample? HiddenEntry;
        internal bool AccessIncomplete;
        internal ProcessFacts? LateProcess;
        internal Action<string,string,int>? Report;
        internal List<AudioSample> Output = [
            new("speakers", "Speakers", "session", "id", "instance", 20, false, true),
            new("hdmi", "HDMI", "session", "id", "instance", 20, false, true),
            new("speakers", null, "system", null, null, 0, true, true)];
        internal List<CameraSample> Devices = [new("interface", "instance", null)];
        internal List<AccessSample> AccessList = [new(new(false,"C:#app.exe"), new(100,0))];
        public void Start(Action<string> broken) => Starts++;
        public void Stop() => Stops++;
        public MediaRead<AudioSample> Audio(string channel)
        {
            if (channel == "microphone") return new([new("mic", "Microphone", "young-parent", null, null, 30, false, false),
                new("mic", "Microphone", "tray", null, null, 40, false, false)]);
            Report?.Invoke(channel, "IAudioSessionControl.GetState", Output.Any(s => s.Running == null) ? 5 : 0);
            return new(Output);
        }
        // 20 is a helper of the editor's own executable, 30 is older than the editor, 40 is another program the editor launched.
        public IReadOnlyList<ProcessFacts> ProcessChain(string channel, uint pid, ProcessFacts? known) =>
            pid == 50 ? (LateProcess == null ? [] : [LateProcess]) :
            [new("", pid, pid == 30 ? 100 : 200, pid == 40 ? "C:\\Tray.exe" : "c:\\editor.exe", "", "Helper", false),
             new("", 10, 123, "C:\\Editor.exe", null, null, null)];
        public MediaRead<CameraSample> Cameras() => new(Devices);
        public AccessSample? AccessByName(string capability, AccessKey key, out bool complete)
        {
            complete = !AccessIncomplete;
            return HiddenEntry?.Key == key ? HiddenEntry : Access(capability).Items.Find(s => s.Key == key && s.Values.Start is not <= 0);
        }
        public MediaRead<AccessSample> Access(string capability) => capability == "microphone" ? new(AccessList, !AccessIncomplete) :
            new([new(new(true,"package"), new(10,99))]);
    }

    sealed class Fixture : IDesktopSource
    {
        public ProcessFacts Editor = new("one",10,123,"C:\\Editor.exe","","Editor",null);
        public ProcessFacts Browser = new("two",11,456,"C:\\Browser.exe","Pkg!Browser","Browser",false);
        public Action<string,string,int>? Report;
        public nint Handle = 10;
        public HashSet<nint> Live = [10, 11];
        public nint DiesBeforeOwner;
        public bool WithEditor = true;
        public bool? Taskbar = true;
        public long? Idle = 100;
        public Zone? Zone = new("Asia/Shanghai", "iana");
        public string? Text = "A";
        public nint Foreground() => Handle;
        public bool WindowExists(nint hwnd) => Live.Contains(hwnd);
        public ProcessFacts? Owner(nint hwnd)
        {
            if (hwnd != DiesBeforeOwner) return hwnd == 10 ? Editor : Browser;
            Live.Remove(hwnd);
            return null;
        }
        public string? Title(nint hwnd)
        {
            if (!Live.Contains(hwnd)) return null;
            Report?.Invoke("window_title", "fixture/title", Text == null ? 5 : 0);
            return Text;
        }
        public IReadOnlyList<AppSample> Applications() => WithEditor ? [new(Editor, Taskbar), new(Browser, true)] : [new(Browser, true)];
        public Session Session() => new(true, false);
        public long? IdleMilliseconds() { Report?.Invoke("afk", "fixture/idle", Idle == null ? 5 : 0); return Idle; }
        public HashSet<int> Up = [];
        public bool KeyDown(int vk) => !Up.Contains(vk);
        public Zone? TimeZone() => Zone;
        public long MonotonicNanoseconds() => 10000;
    }
}
