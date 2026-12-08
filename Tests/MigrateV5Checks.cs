#:project ../Host/Cli/Orisumi.Cli.csproj
#:property AssemblyName=MigrateV5Checks
#:property PublishAot=false

using System.Security.Cryptography;
using System.Text.Json;
using System.CommandLine;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Core;

var temp = Directory.CreateTempSubdirectory("orisumi-migrate-");
var store = new Store(Path.Combine(temp.FullName, "store"));
var boundary = DateTimeOffset.Parse("2026-12-01T00:00:00Z").ToUnixTimeMilliseconds();
var ids = new Dictionary<string, string>();
try
{
    var localHost = HostIdentity.Read();
    var foreignSource = localHost.Platform == "windows" ? "macos" : "windows";
    foreach (var source in new[] { "macos", "windows", "browser", "claude", "codex", "sync" })
    {
        var id = ids[source] = Guid.NewGuid().ToString("N");
        var dir = Directory.CreateDirectory(Path.Combine(store.Root, "observations", source));
        using var db = DatabaseSnapshot.Open(Path.Combine(dir.FullName, id + ".sqlite"), SqliteOpenMode.ReadWriteCreate);
        using var cmd = db.CreateCommand();
        var foreign = source == foreignSource;
        cmd.Execute("""
            CREATE TABLE database_identity(database_id,platform,hardware_uuid,machine_guid);
            INSERT INTO database_identity VALUES($p0,$p1,$p4,$p5);
            CREATE TABLE host_observations(observation_id,host_name);
            INSERT INTO host_observations VALUES(1,'Fixture');
            CREATE TABLE capture_runs(run_id,started_at_utc_ms,confirmed_until_utc_ms,stopped_at_utc_ms,stop_reason,host_observation_id);
            INSERT INTO capture_runs VALUES(1,$p2,$p3,$p3,'completed',1);
            CREATE TABLE capture_read_failures(run_id,observed_at_utc_ms,scope,error);
            INSERT INTO capture_read_failures VALUES(1,$p2,'fixture','failed read');
            """, id, foreign ? foreignSource : localHost.Platform, boundary - 1000, boundary + 1000,
            foreign ? "foreign-device" : localHost.HardwareUuid ?? "test-device",
            foreign ? "foreign-guid" : localHost.MachineGuid);
        cmd.Execute(source switch
        {
            "macos" => """
                CREATE TABLE capture_channel_events(run_id,run_sequence,observed_at_utc_ms,channel,available);
                INSERT INTO capture_channel_events VALUES(1,1,$p0-50,'input',1),(1,6,$p0+10,'input',0);
                CREATE TABLE capture_permission_events(run_id,run_sequence,observed_at_utc_ms,permission,event_kind);
                INSERT INTO capture_permission_events VALUES(1,8,$p0+25,'accessibility','snapshot_granted');
                CREATE TABLE screen_lock_events(run_id,run_sequence,observed_at_utc_ms,event_kind,is_locked);
                INSERT INTO screen_lock_events VALUES(1,2,$p0-40,'changed',1);
                CREATE TABLE mouse_button_events(run_id,run_sequence,observed_at_utc_ms,event_kind,button,x_points,y_points);
                INSERT INTO mouse_button_events VALUES(1,3,$p0-30,'button_down',0,1,2),(1,4,$p0-10,'button_up',0,3,4),
                    (1,5,$p0+1,'button_down',0,5,6),(1,7,$p0+20,'button_up',0,7,8);
                """,
            "windows" => """
                CREATE TABLE foreground_app_events(run_id,run_sequence,observed_at_utc_ms,event_kind,has_app,process_instance_id);
                INSERT INTO foreground_app_events VALUES(1,2,$p0+5,'activated',1,NULL);
                CREATE TABLE window_focus_instances(focus_id,run_id,process_instance_id,hwnd);
                INSERT INTO window_focus_instances VALUES('w-null',1,NULL,42);
                CREATE TABLE focused_window_events(run_id,run_sequence,observed_at_utc_ms,event_kind,has_window,focus_id);
                INSERT INTO focused_window_events VALUES(1,3,$p0+6,'changed',1,'w-null');
                CREATE TABLE capability_access_entries(entry_id,capability,is_packaged,entry_key);
                INSERT INTO capability_access_entries VALUES('key','webcam',1,'cam');
                CREATE TABLE capability_access_observations(run_id,run_sequence,observed_at_utc_ms,event_kind,entry_id,is_in_use,started_at_filetime,stopped_at_filetime);
                INSERT INTO capability_access_observations VALUES(1,1,$p0,'changed','key',1,100,NULL);
                """,
            "browser" => """
                INSERT INTO capture_runs VALUES(2,$p0+1000,$p0+2000,$p0+2000,'completed',1);
                CREATE TABLE browser_runs(run_id,browser,profile_id,browser_session);
                INSERT INTO browser_runs VALUES(1,'chrome','pf','s'),(2,'chrome','pf','s');
                CREATE TABLE downloads(download_key,browser,profile_id,download_id,url,started_at_utc_ms);
                INSERT INTO downloads VALUES(1,'chrome','pf',9,'https://test',$p0);
                CREATE TABLE download_observations(observation_id,run_id,run_sequence,observed_at_utc_ms,kind,download_key);
                INSERT INTO download_observations VALUES(1,1,1,$p0,'snapshot',1),(2,2,1,$p0+1000,'snapshot',1);
                CREATE TABLE download_state_observations(observation_id,state,ended_at_utc_ms);
                INSERT INTO download_state_observations VALUES(1,'complete',$p0),(2,'complete',$p0);
                CREATE TABLE bookmarks(bookmark_key,browser,profile_id,bookmark_id,node_kind);
                INSERT INTO bookmarks VALUES(1,'chrome','pf','bm','bookmark');
                CREATE TABLE bookmark_observations(observation_id,run_id,run_sequence,observed_at_utc_ms,kind);
                INSERT INTO bookmark_observations VALUES(1,1,2,$p0,'snapshot'),(2,2,2,$p0+1000,'snapshot');
                CREATE TABLE bookmark_title_events(observation_id,bookmark_key,title);
                INSERT INTO bookmark_title_events VALUES(1,1,'bookmark'),(2,1,'bookmark');
                CREATE TABLE tabs(tab_key,tab_id,profile_id,browser_session);
                INSERT INTO tabs VALUES(1,7,'pf','s');
                CREATE TABLE tab_observations(observation_id,browser_session,run_id,run_sequence,observed_at_utc_ms,event_kind);
                INSERT INTO tab_observations VALUES(3,'s',1,3,$p0+2,'updated');
                CREATE TABLE tab_url_observations(observation_id,tab_key,url);
                CREATE TABLE tab_title_observations(observation_id,tab_key,title);
                INSERT INTO tab_url_observations VALUES(3,1,'url');
                INSERT INTO tab_title_observations VALUES(3,1,'tab title');
                CREATE TABLE visits(browser,profile_id,visit_id,visited_at_utc_ms,url);
                INSERT INTO visits VALUES('chrome','pf','9',$p0-900000,'url');
                CREATE TABLE history_page_title_observations(observation_id,browser,profile_id,url,title,observed_at_utc_ms);
                INSERT INTO history_page_title_observations VALUES(4,'chrome','pf','url','Page title',$p0);
                CREATE TABLE browser_rejected_deliveries(run_id,profile_id,queue_id,sequence,scope,observed_at_utc_ms,payload_json,error);
                INSERT INTO browser_rejected_deliveries VALUES(1,'pf','q',1,'tabs',$p0+5,'{}','bad payload');
                """,
            "claude" => """
                CREATE TABLE sessions(session_id,parent_session_id);
                INSERT INTO sessions VALUES('abc',NULL);
                CREATE TABLE source_file_events(event_id,run_id,source_id,source_path,observed_at_utc_ms,kind,file_identity,previous_offset,observed_length);
                INSERT INTO source_file_events VALUES(1,1,'src1','/tmp/a.jsonl',$p0,'initial','id1',0,100);
                CREATE TABLE transcript_events(observation_id,session_id,uuid,created_at_utc_ms,is_sidechain,row_type);
                INSERT INTO transcript_events VALUES(1,'abc','uuid',$p0-10000,0,'user');
                CREATE TABLE event_contents(observation_id,payload_json);
                INSERT INTO event_contents VALUES(1,'{"text":"hello"}');
                """,
            "codex" => """
                CREATE TABLE threads(thread_id,cwd);
                INSERT INTO threads VALUES('thread','work');
                CREATE TABLE rollouts(rollout_id,name);
                INSERT INTO rollouts VALUES(1,'r1.jsonl');
                CREATE TABLE source_file_events(event_id,run_id,rollout_id,source_path,file_identity,observed_at_utc_ms,kind,previous_offset,observed_length);
                INSERT INTO source_file_events VALUES(1,1,1,'/tmp/r1.jsonl','fid1',$p0,'initial',0,50);
                CREATE TABLE turns(thread_id,turn_id,started_at_utc_ms);
                INSERT INTO turns VALUES('thread','t1',$p0-1);
                CREATE TABLE rollout_events(event_id,run_id,thread_id,turn_id,kind,started_at_utc_ms,completed_at_utc_ms);
                INSERT INTO rollout_events VALUES(1,1,'thread','t1','turn_completed',$p0-1,$p0+1);
                """,
            _ => """
                CREATE TABLE sync_sessions(session_id,run_id,role,peer_endpoint,started_at_utc_ms,ended_at_utc_ms,outcome,bytes_sent,bytes_received);
                INSERT INTO sync_sessions VALUES(1,1,'initiator','peer',$p0,$p0+2,'completed',5,6);
                CREATE TABLE sync_clock_samples(session_id,sample_index,local_sent_at_utc_us,peer_received_at_utc_us,peer_sent_at_utc_us,local_received_at_utc_us);
                INSERT INTO sync_clock_samples VALUES(1,0,1,2,3,4);
                CREATE TABLE sync_transfers(session_id,direction,source,database_id,outcome,pages,payload_bytes);
                INSERT INTO sync_transfers VALUES(1,'pull','browser','abc','created',1,4096);
                """,
        }, boundary);
    }
    var rules = Path.Combine(store.Root, "rules", "titles.json");
    Directory.CreateDirectory(Path.GetDirectoryName(rules)!);
    File.WriteAllText(rules, """{"rules":[]}""");
    var current = Directory.CreateDirectory(Path.Combine(store.State, "current")).FullName;
    File.WriteAllText(Path.Combine(current, "macos.json"), "{}");
    var before = Files(store.Root);
    // Default dry-run skips foreign Windows copy so two devices never mint conflicting r1 digests;
    // trailing directory separator on --store is accepted without false symlink error.
    var defaultPreview = await Run("migrate", "v5", "--dry-run");
    Check(defaultPreview.GetProperty("skipped_foreign").GetArrayLength() == 1 &&
        defaultPreview.GetProperty("sources").GetArrayLength() == 6, "default migration skips foreign host copy");
    var preview = await Run("migrate", "v5", "--dry-run", "--include-foreign");
    Check(preview.GetProperty("sources").GetArrayLength() == 7 && preview.GetProperty("skipped_foreign").GetArrayLength() == 0 &&
        Files(store.Root).SequenceEqual(before) &&
        !Directory.Exists(store.ArchiveRoot) && !Directory.Exists(store.FactsRoot), "dry run preserves sources and layout");
    // A failure after several source conversions must leave every original in place.
    File.WriteAllText(rules, "invalid");
    await Reject();
    File.WriteAllText(rules, """{"rules":[]}""");
    Check(Files(store.Root).SequenceEqual(before), "invalid rules roll back staging");
    var occupied = store.StreamDirectory("facts", "windows", ids["windows"]);
    Directory.CreateDirectory(occupied);
    File.WriteAllText(Path.Combine(occupied, "keep"), "keep");
    await Reject();
    File.Delete(Path.Combine(occupied, "keep"));
    var report = await Run("migrate", "v5", "--include-foreign");
    Check(report.GetProperty("sources").GetArrayLength() == 7, "structured report");
    Check(Files(Path.Combine(store.ArchiveRoot, "v5")).SequenceEqual(before) &&
        !Directory.Exists(Path.Combine(store.Root, "observations")) && !File.Exists(rules), "byte-identical archive");
    foreach (var (cat, source, id) in store.AllSegmentStreams())
    foreach (var (path, _) in store.LatestSegments(cat, source, id))
    {
        var result = SegmentChecker.Check(path);
        Check(new FileInfo(path).IsReadOnly && result.Valid && result.Segment?.SealedAt != null, path);
    }
    Check(Query("macos", "SELECT count(*) FROM mouse_press WHERE held_ms=20") == 1 &&
        Query("macos", "SELECT count(*) FROM mouse_press WHERE held_ms IS NULL") == 1 &&
        Query("macos", "SELECT count(*) FROM _coverage WHERE mode='permission' AND scope='accessibility'") == 1 &&
        Query("macos", "SELECT count(*) FROM system WHERE op='carry' AND locked=1") == 1, "mouse pairs, input gap, permission and monthly carry");
    Check(Query("windows", "SELECT count(*) FROM capability_access WHERE cleared='stopped_ft'") == 1 &&
        Query("windows", "SELECT count(*) FROM focus WHERE unknown='process'") == 1 &&
        Query("windows", "SELECT count(*) FROM window WHERE key='w-null' AND unknown='process'") == 1, "capability clear and NULL foreground process");
    Check(Query("browser", "SELECT count(*) FROM download WHERE op='set'") == 1 &&
        Query("browser", "SELECT count(*) FROM bookmark WHERE op='set'") == 1 &&
        Query("browser", "SELECT count(*) FROM _coverage WHERE mode='snapshot' AND evidence='complete'") == 4 &&
        Query("browser", "SELECT count(*) FROM rejected_delivery WHERE error='bad payload'") == 1 &&
        Query("browser", "SELECT count(*) FROM tab WHERE title='tab title' AND url='url'") == 1 &&
        Query("browser", $"SELECT count(*) FROM visit WHERE at={boundary-1000} AND visited_at={boundary-900000}") == 1 &&
        Query("browser", "SELECT count(*) FROM page WHERE title='Page title'") == 1, "browser reconciliation, rejected deliveries and history");
    Check(Query("claude", $"SELECT count(*) FROM event WHERE at={boundary-1000} AND content LIKE '%hello%'") == 1 &&
        Query("claude", "SELECT count(*) FROM source_file WHERE key='src1'") == 1 &&
        Query("codex", $"SELECT count(*) FROM item WHERE at={boundary+1}") == 1 &&
        Query("codex", "SELECT count(*) FROM source_file WHERE key='r1.jsonl'") == 1 &&
        Query("codex", "SELECT count(*) FROM turn WHERE key='thread/t1' AND status='completed'") == 1 &&
        Query("sync", "SELECT count(*) FROM session JOIN transfer USING(session_id) JOIN clock_sample USING(session_id) WHERE session_id='v5-1'") == 1,
        "agent events, source_file, codex turns and sync joins");
    var day = await Run("day", "--date", "2026-12-01", "--time-zone", "UTC");
    Check(day.GetProperty("devices").GetArrayLength() > 0, "day reads migrated devices");
    Check((await Run("rules", "list", "--json")).ToString().Contains("title_rules"), "rules list");
    Check((await Run("capture", "coverage", "--from", "2026-11-30T23:00:00Z", "--to", "2026-12-01T01:00:00Z"))
        .ToString().Contains("failed read"), "capture coverage");
    var export = await Run("export", Path.Combine(temp.FullName, "export"));
    Check(export.ToString().Contains("exported"), "export");
    Check((await Run("migrate", "v5")).GetProperty("sources").GetArrayLength() == 0, "second migration is a no-op");
    Console.WriteLine("PASS: dry run, failure isolation, sealed monthly segments, six sources, rules, original bytes and four readers");
}
finally
{
    foreach (var path in Directory.EnumerateFiles(temp.FullName, "*.sqlite", SearchOption.AllDirectories)) Store.SetReadOnly(path, false);
    temp.Delete(true);
}

IEnumerable<(string Path, string Hash)> Files(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
    .Select(path => (Path.GetRelativePath(root, path), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))).Order().ToArray();
async Task<JsonElement> Run(params string[] args)
{
    using var output = new StringWriter();
    var root = Commands.Create(output);
    var result = root.Parse([.. args, "--store", store.Root + Path.DirectorySeparatorChar]);
    Check(result.Errors.Count == 0, string.Join(", ", result.Errors));
    Check(await result.InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }) == 0, string.Join(" ", args));
    using var doc = JsonDocument.Parse(output.ToString());
    return doc.RootElement.Clone();
}
async Task Reject()
{
    try { await Run("migrate", "v5", "--include-foreign"); }
    catch (InvalidDataException) { return; }
    throw new Exception("accepted invalid migration");
}
long Query(string source, string sql) => store.LatestSegments("facts", source, ids[source]).Sum(item =>
{
    using var db = DatabaseSnapshot.OpenStandalone(item.Path);
    using var cmd = db.CreateCommand();
    return (long)cmd.Scalar(sql)!;
});
static void Check(bool valid, string message) { if (!valid) throw new Exception(message); }
