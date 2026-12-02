#:project ../Collectors/Windows/Orisumi.Collectors.Windows.csproj
#:property AssemblyName=WindowsObservationChecks
#:property PublishAot=false
#:property AllowUnsafeBlocks=true

using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Collectors.Windows;
using Orisumi.Core;

var temp = Directory.CreateTempSubdirectory("orisumi-windows-check-");
try
{
    using var writer = new CaptureWriter(temp.FullName, WindowsForeground.Collector, (c, r) =>
        c.Execute("INSERT INTO capture_run_configuration VALUES($p0,$p1,$p2,$p3,0,0,0,$p4)", r, 300000, true, true, Environment.IsPrivilegedProcess));
    var source = new Fixture();
    var observe = new WindowsObservations(source, true, 300000, input: true);
    observe.InputRegistered(true);
    source.Report = observe.ReadStatus;
    var editor = source.Editor;
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
        DataSource = new Store(temp.FullName).CurrentDatabase("windows"), Pooling = false, Mode = SqliteOpenMode.ReadOnly
    }.ToString());
    db.Open();
    observe.Start();
    observe.Display(false);
    Save();
    var initial = Number("SELECT COUNT(*) FROM capture_channel_events");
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

    Check(Text("SELECT group_concat(value,',') FROM (SELECT coalesce(has_app,'?') value FROM foreground_app_events ORDER BY run_sequence)") ==
        "1,1,1,0,1,0,1,1,1", "foreground A B A, empty, destroyed windows, and back");
    Check(Number("SELECT COUNT(*) FROM window_focus_instances WHERE hwnd=10") == 4 &&
        Number("SELECT COUNT(*) FROM window_focus_instances WHERE hwnd IN (12,13)") == 0, "returning to one HWND starts another focus interval");
    Check(Number("SELECT COUNT(*) FROM focused_window_events WHERE event_kind='read_failed'") == 0 &&
        Number("SELECT COUNT(*) FROM capture_channel_events WHERE channel IN ('windows','window_title') AND reason='read_failed'") == 1,
        "destroyed windows are not failed reads; only the failed title is");
    Check(Number("SELECT COUNT(*) FROM window_history WHERE window_title=''") == 1 &&
        Number("SELECT COUNT(*) FROM window_title_observations WHERE title IS NULL") == 1, "empty and failed titles stay distinct");
    Check(Number("SELECT COUNT(*) FROM process_instances WHERE app_name='Editor' AND is_elevated=1") == 1,
        "process identity fills unknown fields only");
    Check(Number("SELECT COUNT(*) FROM afk_events") == 5 && Number("SELECT COUNT(*) FROM afk_events WHERE state IS NULL") == 1, "idle threshold and failed read");
    Check(Number("SELECT COUNT(*) FROM time_zone_events") == 4 && Number("SELECT COUNT(*) FROM clock_events") == 2, "time zone snapshots and clock adjustment");
    Check(Number("SELECT COUNT(*) FROM capture_read_failures WHERE error LIKE '%win32=5%'") == 2, "failed title and idle reads carry the native code");
    Check(Number("SELECT COUNT(*) FROM taskbar_app_intervals WHERE process_instance_id='one'") == 3, "taskbar presence changes independently");
    // As if the clock went back: intervals that ended on an observed change keep that end; only open ones take the confirmation.
    using (var rewind = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db.DataSource, Pooling = false }.ToString()))
    {
        rewind.Open();
        using var transaction = rewind.BeginTransaction();
        object? Query(string sql)
        {
            using var c = rewind.CreateCommand();
            c.Transaction = transaction;
            c.CommandText = sql;
            return c.ExecuteScalar();
        }
        string[] Ends() => (Query("SELECT group_concat(run_sequence || ':' || stopped_at_utc_ms) FROM (SELECT * FROM taskbar_app_intervals ORDER BY run_sequence)") as string)!.Split(',');
        var observed = Ends();
        Query("UPDATE capture_runs SET confirmed_until_utc_ms=0");
        var after = Ends();
        Check(after.Length == observed.Length && after.Zip(observed).All(pair => pair.First == pair.Second || pair.First.EndsWith(":0", StringComparison.Ordinal)) &&
            after.Any(end => !end.EndsWith(":0", StringComparison.Ordinal)) && after.Any(end => end.EndsWith(":0", StringComparison.Ordinal)),
            $"an observed end outranks an earlier confirmation; only open intervals take it: {string.Join(",", observed)} -> {string.Join(",", after)}");
        transaction.Rollback();
    }

    observe.Key(0x11, 0x1d, false, true);   // Ctrl down
    observe.Key(0x43, 0x2e, false, true);   // C down
    observe.Key(0x43, 0x2e, false, true);   // auto-repeat while held
    observe.Key(0x43, 0x2e, false, false);  // C up
    observe.Key(0x11, 0x1d, false, false);  // Ctrl up
    observe.Key(0x11, 0x1d, true, true);    // right Ctrl (E0) is a different key from left Ctrl
    observe.Key(0x11, 0x1d, true, false);
    observe.Key(0xff, 0x2a, false, true);   // fake key around an E1 sequence
    observe.MouseButton(0, true, (10, 20));
    observe.MouseButton(4, false, null);
    source.Idle = 300000; observe.Idle();
    source.Idle = 5; observe.Activity();    // input while idle reads activity at once
    observe.Key(0x41, 0x1e, false, true);   // A, still held when observation is interrupted below
    Save();
    Check(Number("SELECT COUNT(*) FROM keyboard_presses") == 3 &&
        Number("SELECT modifiers_at_press FROM keyboard_presses WHERE vk_code=0x43") == 2 &&
        Number("SELECT COUNT(*) FROM keyboard_presses WHERE vk_code=0x43 AND released_at_utc_ms >= pressed_at_utc_ms") == 1 &&
        Number("SELECT COUNT(*) FROM keyboard_presses WHERE vk_code=0x11 AND is_extended=1 AND modifiers_at_press=0") == 1,
        "one row per press with modifiers held at press; repeats and fake keys are not presses");
    Check(Number("SELECT COUNT(*) FROM mouse_button_events WHERE event_kind='button_down' AND button=0 AND x_pixels=10 AND y_pixels=20") == 1 &&
        Number("SELECT COUNT(*) FROM mouse_button_events WHERE event_kind='button_up' AND button=4 AND x_pixels IS NULL") == 1,
        "mouse buttons with known and unknown cursor positions");
    using (var edit = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db.DataSource, Pooling = false }.ToString()))
    {
        edit.Open();
        // Pressed and released; released after the input channel dropped; released never seen; a release without a press.
        Execute(edit, """
            BEGIN;
            CREATE TEMP TABLE m(s, t, k, x, y, b);
            INSERT INTO m VALUES (1,1000,'button_down',1,2,0),(2,1100,'button_up',3,4,0),(3,1200,'button_down',5,6,1),
            (5,1300,'button_up',7,8,1),(6,1400,'button_down',9,9,2),(7,1500,'button_down',9,9,2),(8,1600,'button_up',9,9,3);
            INSERT INTO mouse_button_events(run_id, run_sequence, observed_at_utc_ms, event_kind, x_pixels, y_pixels, button)
            SELECT (SELECT MAX(run_id) FROM capture_runs), 1000000 + s, t, k, x, y, b FROM m;
            INSERT INTO capture_channel_events(run_id, run_sequence, observed_at_utc_ms, channel, available, reason)
            SELECT MAX(run_id), 1000004, 1250, 'input', 0, 'fixture' FROM capture_runs;
            """);
        Check(Values(edit, """
            SELECT button || ':' || pressed_at_utc_ms || ':' || pressed_x_pixels || ':' || COALESCE(released_at_utc_ms, '-') || ':' || COALESCE(released_x_pixels, '-')
            FROM mouse_button_presses WHERE run_sequence > 1000000 ORDER BY run_sequence
            """) == "0:1000:1:1100:3,1:1200:5:-:-,2:1400:9:-:-,2:1500:9:-:-",
            "mouse presses pair a release only when nothing was missed in between");
        Execute(edit, "ROLLBACK");
    }
    Check(Text("SELECT group_concat(state,',') FROM (SELECT state FROM afk_events ORDER BY run_sequence DESC LIMIT 2)") == "active,idle",
        "input while idle returns to active immediately");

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
    Check(Number("SELECT COUNT(*) FROM keyboard_presses WHERE vk_code=0x11 AND is_extended=0 AND released_at_utc_ms IS NULL") == 1 &&
        Number("SELECT COUNT(*) FROM keyboard_presses WHERE vk_code=0x11 AND is_extended=0 AND released_at_utc_ms IS NOT NULL") == 2 &&
        Number("SELECT modifiers_at_press FROM keyboard_presses WHERE vk_code=0x42") == 2 &&
        Number("SELECT COUNT(*) FROM keyboard_presses WHERE vk_code=0x11 AND is_extended=1 AND released_at_utc_ms IS NULL") == 0 &&
        Number("SELECT modifiers_at_press FROM keyboard_presses WHERE vk_code=0x44") == 2,
        "a held key the system reports up on two checks ends without a release; one check or a seen release does not end it");

    observe.Sleep(true); observe.Sleep(true);
    observe.SessionChanged(false);
    observe.Sleep(false); observe.Sleep(false);
    observe.Reconcile(true); observe.Clock(); observe.TimeZone();
    Save();
    var before = Number("SELECT COUNT(*) FROM foreground_app_events");
    observe.SessionChanged(true);
    Save();
    Check(Number("SELECT COUNT(*) FROM foreground_app_events") == before+1 && Number("SELECT COUNT(*) FROM afk_events") == 8 &&
        Number("SELECT COUNT(*) FROM clock_events") == 3 && Number("SELECT COUNT(*) FROM time_zone_events") == 5,
        "nested interruptions resume only once with fresh initial values");
    Check(Number("SELECT COUNT(*) FROM keyboard_presses WHERE vk_code=0x41 AND released_at_utc_ms IS NULL") == 1 &&
        Number("SELECT COUNT(*) FROM capture_channel_events WHERE channel='input' AND available=0 AND reason='system_sleep'") == 1 &&
        Number("SELECT COUNT(*) FROM capture_channel_events WHERE channel='input' AND available=1") == 2,
        "an interruption ends held keys without a release and pauses the input channel");
    Check(Number("SELECT COUNT(*) FROM capture_channel_events WHERE channel='applications' AND available=0") == 1 &&
        Number("SELECT COUNT(*) FROM capture_channel_events") > initial, "lock and display transitions do not interrupt applications");
    observe.ReadProcessStatus(10, "QueryFullProcessImageName", 5);
    source.WithEditor = false; observe.Applications(); observe.Applications(); Save();
    Check(Number("SELECT COUNT(*) FROM running_app_observations WHERE event_kind='disappeared' AND process_instance_id='one'") == 1, "process exit recorded once");
    source.WithEditor = true;
    source.Editor = editor with { Id = "three", Created = 999 };
    observe.Applications(); Save();
    Check(Number("SELECT COUNT(*) FROM process_instances WHERE pid=10") == 2, "PID reuse starts another process instance");

    observe.ReadProcessStatus(10, "QueryFullProcessImageName", 5);
    Save();
    Check(Number("SELECT COUNT(*) FROM capture_read_failures WHERE error='QueryFullProcessImageName pid=10: win32=5'") == 2,
        "a new process reusing a PID reports its own access failure");

    var confirmation = Number("SELECT confirmed_until_utc_ms FROM capture_runs");
    var invalid = new Batch(confirmation+1000, [
        (c,r) => c.Execute("INSERT INTO clock_events VALUES($p0,100000,1,'changed',1)",r),
        (c,r) => c.Execute("INSERT INTO clock_events VALUES($p0,100000,2,'changed',2)",r)
    ]);
    try { invalid.Commit(writer); throw new Exception("expected batch failure"); }
    catch (IOException) { }
    Check(Number("SELECT COUNT(*) FROM clock_events WHERE run_sequence=100000") == 0 &&
        Number("SELECT confirmed_until_utc_ms FROM capture_runs") == confirmation &&
        Number("SELECT COUNT(*) FROM capture_read_failures WHERE error LIKE '%UNIQUE%'") == 1, "failed batch rolls back facts and confirmation");

    using (var desktop = new DesktopSource { ProcessStatus = observe.ReadProcessStatus, ForgetFailures = observe.ForgetProcessFailures })
    {
        desktop.Report(701, "OpenProcess", 5);
        desktop.ForgetAbsentProcesses([], foreground: 701);
        desktop.Report(701, "OpenProcess", 5);
        Save();
        Check(Number("SELECT COUNT(*) FROM capture_read_failures WHERE error='OpenProcess pid=701: win32=5'") == 1,
            "a foreground PID outside the taskbar retains its continuous failure");
        desktop.ForgetAbsentProcesses([], foreground: 0);
        desktop.Report(701, "OpenProcess", 5);
        Save();
        Check(Number("SELECT COUNT(*) FROM capture_read_failures WHERE error='OpenProcess pid=701: win32=5'") == 2,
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
    writer.Stop();
    CheckMedia(Path.Combine(temp.FullName, "media"));
    CheckMediaBoundaries(Path.Combine(temp.FullName, "media-boundaries"));
    CheckWasapiLifetimes();
    CheckConsentRegistry();
    CheckConfigurationUpgrade(Path.Combine(temp.FullName, "upgrade"));
    Console.WriteLine("PASS: Windows desktop observations, media sessions and attribution, camera and access snapshots, interruptions, schema upgrade and batch rollback");

    void Save() => observe.Flush().Commit(writer);
    object? Scalar(string sql) { using var c = db.CreateCommand(); c.CommandText = sql; return c.ExecuteScalar(); }
    long Number(string sql) => (long)Scalar(sql)!;
    string Text(string sql) => (string)Scalar(sql)!;
    void Execute(SqliteConnection on, string sql) { using var c = on.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
    string Values(SqliteConnection on, string sql)
    {
        using var c = on.CreateCommand();
        c.CommandText = sql;
        using var reader = c.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetString(0));
        return string.Join(",", values);
    }
}
finally { temp.Delete(true); }

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

static void CheckConfigurationUpgrade(string store)
{
    using (var initial = new CaptureWriter(store, WindowsForeground.Collector))
        initial.Run((c, run) => c.Execute("""
            INSERT INTO capture_run_configuration(run_id,afk_threshold_ms,capture_windows,capture_input) VALUES($p0,300000,1,1)
            """, run));
    using (var old = new SqliteConnection(new SqliteConnectionStringBuilder {
        DataSource = new Store(store).CurrentDatabase("windows"), Pooling = false
    }.ToString()))
    {
        old.Open();
        using var command = old.CreateCommand();
        foreach (var column in new[] { "capture_microphone", "capture_audio_output", "capture_camera", "is_elevated" })
            command.Execute($"ALTER TABLE capture_run_configuration DROP COLUMN {column}");
    }
    using var upgraded = new CaptureWriter(store, WindowsForeground.Collector);
    Check(upgraded.Run((c, _) => (long)c.Scalar("""
        SELECT count(*) FROM capture_run_configuration WHERE capture_input=1 AND capture_microphone IS NULL
            AND capture_audio_output IS NULL AND capture_camera IS NULL AND is_elevated IS NULL
        """)!) == 1, "released configuration upgrades additively with unknown flags for old runs");
}

static void CheckMedia(string store)
{
    var source = new Fixture { WithEditor = false, Handle = 0 };
    var media = new MediaFixture();
    string? cameraId = null;
    for (int pass = 1; pass <= 2; pass++)
    {
        using var writer = new CaptureWriter(store, WindowsForeground.Collector);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = new Store(store).CurrentDatabase("windows"), Pooling = false, Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        db.Open();
        var observe = new WindowsObservations(source, false, 300000, media: media, options: new(true, true, true));
        media.Report = observe.ReadStatus;
        // Process IDs in the production source are run-local handles.
        source.Editor = source.Editor with { Id = "editor-" + pass };
        source.Browser = source.Browser with { Id = "browser-" + pass };
        observe.Start();
        Save();
        if (pass == 2)
        {
            Check(Result("SELECT camera_device_id FROM camera_device_presence_events WHERE run_id=2") == cameraId,
                "a camera retains its identity across runs");
            Check(Result("SELECT count(*) FROM capability_access_observations WHERE run_id=2 AND event_kind='snapshot'") == "2" &&
                Result("SELECT count(*) FROM capability_access_entries") == "3", "next run snapshots existing entries again");
            break;
        }
        cameraId = Result("SELECT camera_device_id FROM camera_devices");
        Check(Result("SELECT count(*) FROM audio_sessions") == "4" &&
            Result("SELECT count(DISTINCT endpoint_id) FROM audio_sessions WHERE pid=20") == "2",
            "one process on two endpoints has two sessions, system sound is skipped");
        Check(Result("""
            SELECT count(*) FROM audio_session_presence_events p JOIN audio_output_observations o USING(run_id,run_sequence,audio_session_id)
            WHERE p.event_kind='snapshot' AND p.observed_at_utc_ms=o.observed_at_utc_ms AND o.is_running=1
            """) == "2", "silent active sessions share their initial observation with presence");
        Check(Result("SELECT count(*) FROM audio_sessions WHERE process_instance_id IS NOT NULL") == "0",
            "unobserved parent and parent younger than child cannot be attributed");
        Check(Result("SELECT count(*) FROM capability_access_observations WHERE event_kind='snapshot' AND is_in_use=1 AND stopped_at_filetime IS NULL") == "1" &&
            Result("SELECT count(*) FROM capability_access_observations WHERE event_kind='snapshot' AND is_in_use=0 AND stopped_at_filetime=99") == "1",
            "ConsentStore snapshots stopped and in-use entries");
        observe.Reconcile(true);
        Check(observe.Flush().Facts.Count == 0, "unchanged media values do not enqueue database writes");
        source.WithEditor = true;
        observe.Applications(); Save();
        Check(Result("SELECT count(*) FROM audio_sessions WHERE pid=20 AND process_instance_id='editor-1'") == "2" &&
            Result("SELECT count(*) FROM audio_sessions WHERE pid IN (30, 40) AND process_instance_id IS NULL") == "2",
            "later application observation links helpers of the same executable to the older parent only");

        media.Output[0] = media.Output[0] with { Running = false };
        observe.RefreshMedia("audio_output");
        media.Output[0] = media.Output[0] with { Running = null };
        observe.RefreshMedia("audio_output"); observe.RefreshMedia("audio_output"); Save();
        Check(Result("SELECT count(*) FROM audio_output_observations WHERE is_running IS NULL") == "1" &&
            Result("SELECT count(*) FROM capture_read_failures WHERE scope='audio_output' AND error LIKE '%GetState%5'") == "1",
            "unreadable state changes to NULL with its failure");
        var removed = media.Output[0];
        media.Output.RemoveAt(0);
        observe.RefreshMedia("audio_output"); Save();
        Check(Result("""
            SELECT count(*) FROM audio_session_presence_events p JOIN audio_output_observations o USING(run_id,run_sequence,audio_session_id)
            WHERE p.event_kind='disappeared' AND o.is_running=0
            """) == "1", "disappearance from unknown state writes stop and presence together");
        media.Output.Add(removed with { Running = true });
        observe.RefreshMedia("audio_output");
        media.Devices.Clear(); observe.RefreshMedia("camera");
        media.Devices.Add(new("interface", "instance", "Camera")); observe.RefreshMedia("camera");
        media.AccessList[0] = media.AccessList[0] with { Values = new(100, 150) };
        observe.RefreshMedia("microphone_access");
        media.AccessList[0] = media.AccessList[0] with { Values = new(200, 0) };
        observe.RefreshMedia("microphone_access");
        media.AccessList[0] = media.AccessList[0] with { Values = new(0, null) };
        observe.RefreshMedia("microphone_access");
        media.AccessList.Add(new(new(false, "C:#another.exe"), new(300, 0)));
        observe.RefreshMedia("microphone_access"); Save();
        Check(Result("SELECT count(DISTINCT audio_session_id) FROM audio_sessions WHERE endpoint_id='speakers' AND session_instance_identifier='instance'") == "2",
            "a returning WASAPI instance identifier starts a new session after disappearance");
        Check(Result("SELECT group_concat(event_kind,',') FROM (SELECT event_kind FROM camera_device_presence_events ORDER BY run_sequence)") ==
            "snapshot,disappeared,appeared" && Result("SELECT count(*) FROM camera_devices WHERE device_name='Camera'") == "1",
            "camera reappears with its original identity and fills its missing name");
        Check(Result("""
            SELECT group_concat(v,',') FROM (
              SELECT event_kind || '/' || coalesce(started_at_filetime,'?') || '/' || coalesce(is_in_use,'?') || '/' || coalesce(stopped_at_filetime,'?') v
              FROM capability_access_observations JOIN capability_access_entries USING(entry_id)
              WHERE capability='microphone' ORDER BY run_sequence)
            """) == "snapshot/100/1/?,changed/100/0/150,changed/200/1/?,removed/?/?/?,appeared/300/1/?",
            "stop, overwritten start, removal and new key preserve raw registry values");

        observe.SessionChanged(false); observe.Reconcile(true); observe.SessionChanged(true); Save();
        Check(Result("SELECT count(*) FROM capture_channel_events WHERE channel IN ('audio_output','microphone','camera','camera_access','microphone_access') AND available=0 AND reason='session_inactive'") == "5" &&
            media.Stops == 1 && media.Starts == 2, "all media channels interrupt and restart together");
        Check(Result("""
            SELECT count(DISTINCT audio_session_id) FROM audio_session_presence_events JOIN audio_input_observations USING(run_id,run_sequence,audio_session_id)
            WHERE event_kind='snapshot'
            """) == "4" && Result("SELECT count(*) FROM capability_access_observations WHERE event_kind='snapshot'") == "4",
            "fresh audio identities, initial values and full access snapshot after interruption");
        writer.Stop();

        void Save() => observe.Flush().Commit(writer);
        string Result(string sql) { using var c = db.CreateCommand(); c.CommandText = sql; return c.ExecuteScalar()!.ToString()!; }
    }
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
    using var writer = new CaptureWriter(store, WindowsForeground.Collector);
    media.Devices[0] = media.Devices[0] with { Interface = "intérface" };
    media.AccessList[0] = media.AccessList[0] with { Key = new(false, "C:#média.exe") };
    var observe = new WindowsObservations(source, false, 300000, media: media, options: new(true, true, true));
    var errors = new List<string>();
    observe.Start(); Save();
    const string channels = "('microphone','microphone_access','audio_output','camera','camera_access')";
    Expect(Count($"SELECT count(*) FROM capture_coverage WHERE scope IN {channels} AND mode='snapshot' AND evidence='available'") == 5 &&
        Count($"SELECT count(*) FROM capture_method_events WHERE channel IN {channels}") == 0, "five snapshot channels without method events");

    var appKey = media.AccessList[0];
    media.HiddenEntry = appKey;
    media.AccessList.Clear();
    observe.RefreshMedia("microphone_access"); Save();
    Expect(Count("SELECT count(*) FROM capability_access_observations WHERE event_kind='removed'") == 0, "name lookup confirms an entry skipped by enumeration");
    media.HiddenEntry = null;
    media.AccessList.Add(appKey with { Key = new(false, appKey.Key.Name.ToUpperInvariant()) });
    observe.RefreshMedia("microphone_access"); Save();
    Expect(Count("SELECT count(*) FROM capability_access_observations") == 2, "case-only entry change emits no row");
    observe.Sleep(true);
    media.Devices[0] = media.Devices[0] with { Interface = "INTÉRFACE" };
    observe.Sleep(false); Save();
    Expect(Count("SELECT count(*) FROM camera_devices") == 1 && Count("SELECT count(*) FROM capability_access_entries") == 2,
        "durable identities survive case changes across segments");

    var firstSeen = DateTime.UtcNow.AddMinutes(-3).ToFileTimeUtc();
    var late = media.Output[0] with { Handle = "reused-pid", Pid = 50, FirstObservedFiletime = firstSeen };
    media.Output.Add(late);
    media.Output[0] = media.Output[0] with { EndpointName = "Renamed" };
    media.Output[^1] = late with { EndpointName = "Renamed" };
    observe.RefreshMedia("audio_output");
    media.LateProcess = new("", 50, firstSeen + TimeSpan.TicksPerSecond, "C:\\Editor.exe", "", "Reused PID", false);
    observe.RefreshMedia("audio_output"); Save();
    Expect(Count("SELECT count(*) FROM audio_sessions WHERE pid=50 AND created_at_filetime IS NULL AND executable_path IS NULL AND process_instance_id IS NULL") == 1,
        "late metadata for a younger process cannot fill a session identity");
    Expect(Count("SELECT count(*) FROM audio_sessions WHERE endpoint_id='speakers' AND pid=20 AND endpoint_name='Speakers'") == 2 &&
        Count("SELECT count(*) FROM audio_sessions WHERE pid=50 AND endpoint_name='Renamed'") == 1, "only newly observed sessions acquire a changed endpoint name");

    media.Output.RemoveAll(s => s.Endpoint == "speakers" && s.Pid == 20);
    observe.RefreshMedia("audio_output");
    source.WithEditor = true;
    observe.Applications(); Save();
    Expect(Count("SELECT count(*) FROM audio_sessions WHERE endpoint_id='speakers' AND process_instance_id IS NOT NULL") == 0,
        "ended and interrupted sessions leave pending attribution");
    Expect(Count("SELECT count(*) FROM audio_sessions WHERE endpoint_id='hdmi' AND process_instance_id IS NOT NULL") == 1,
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
        SELECT count(*) FROM capability_access_observations o JOIN capability_access_entries e USING(entry_id)
        WHERE e.capability='microphone' AND o.event_kind='snapshot'
        """) == 3, "a recovered unreadable initial entry is a snapshot");
    Check(errors.Count == 0, string.Join(Environment.NewLine, errors));
    void Expect(bool value, string description) { if (!value) errors.Add(description); }
    void Save() => observe.Flush().Commit(writer);
    long Count(string sql) => writer.Run((c, _) => (long)c.Scalar(sql)!);
}

static void CheckConsentRegistry()
{
    // Isolated volatile subtree. It has the ConsentStore value layout and never uses the system's ConsentStore.
    var store = @"Software\Orisumi-RegistryCheck-" + Guid.NewGuid().ToString("N");
    using var root = Registry.CurrentUser.CreateSubKey(store, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
    using var mic = root.CreateSubKey("microphone", RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
    using var app = mic.CreateSubKey("App", RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
    var failures = new List<string>();
    try
    {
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
        }, store))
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
        }
        using var fired = new AutoResetEvent(false);
        // Wake signals the test, deliberately delivering no window message.
        using var watch = new ConsentSource("microphone", () => fired.Set(), (_, _, _) => { }, store);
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
    public void Start() => Starts++;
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
