#:project ../Collectors/Sync/Orisumi.Collectors.Sync.csproj
#:property AssemblyName=SyncChecks
#:property PublishAot=false

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Collectors.Sync;
using Orisumi.Core;

var temp = Directory.CreateTempSubdirectory("orisumi-sync-");
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = timeout.Token;
const long fast = 100_000_000;
var a = Instance.Create(Path.Combine(temp.FullName, "A"), "dev");
var b = Instance.Create(Path.Combine(temp.FullName, "B"), "dev");
var server = new SyncEngine(a);
var client = new SyncEngine(b);
var host = HostIdentity.Read();
const string foreign = "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE";
var id = Guid.NewGuid().ToString("N");
var src = a.Store.Database("fixture", id);
var dst = b.Store.Database("fixture", id);
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var endpoint = listener.LocalEndpoint.ToString()!;
try
{
    if (args is ["--measure", var binary])
    {
        Fixture(a, id, 53 * 1024 * 1024);
        File.WriteAllText(a.Store.SyncConfig, """{"bytes_per_second":100000000}""");
        using var process = Process.Start(new ProcessStartInfo("/usr/bin/time")
        {
            UseShellExecute = false, ArgumentList = { "-l", binary, "--store", a.Store.Root, "now", "--peer", endpoint },
        })!;
        var session = await client.Respond(await listener.AcceptTcpClientAsync(token), fast, token);
        await process.WaitForExitAsync(token);
        Completed(session);
        Check(process.ExitCode == 0, "native sender exit code");
        Console.WriteLine($"snapshot_bytes={new FileInfo(dst).Length}");
        return;
    }

    Fixture(a, id, 2 * 1024 * 1024);
    var (first, sender) = await Exchange();
    Check(first.Transfers is [{ Outcome: "created", Direction: "pull" }] && sender.Transfers.Count == 0, "record only receiver");
    using (var db = DatabaseSnapshot.Open(dst, SqliteOpenMode.ReadOnly))
    using (var cmd = db.CreateCommand())
    {
        Check(cmd.Scalar("PRAGMA integrity_check") is "ok", "integrity");
        cmd.Execute("ATTACH DATABASE $p0 AS original", src);
        foreach (var table in new[] { "database_identity", "capture_runs", "observations" })
            foreach (var (left, right) in new[] { ("main", "original"), ("original", "main") })
                Check(cmd.Scalar($"SELECT * FROM {left}.{table} EXCEPT SELECT * FROM {right}.{table} LIMIT 1") is null, table);
    }
    Check(!new[] { "-wal", "-shm", ".partial" }.Any(s => File.Exists(dst + s)), "standalone snapshot");
    using (var writer = new CaptureWriter(b.Store.Root, SyncEngine.Collector)) first.Record(writer);
    using (var db = DatabaseSnapshot.Open(b.Store.CurrentDatabase("sync")!, SqliteOpenMode.ReadOnly))
    using (var cmd = db.CreateCommand())
    {
        Check(cmd.Scalar("SELECT COUNT(*) FROM sync_clock_samples WHERE local_sent_at_utc_us <= local_received_at_utc_us AND peer_received_at_utc_us <= peer_sent_at_utc_us") is 5L, "persisted clock samples");
        Check(cmd.Scalar("SELECT COUNT(*) FROM sync_transfers WHERE outcome='created'") is 1L &&
            cmd.Scalar("SELECT COUNT(*) FROM sync_sessions WHERE outcome='completed' AND bytes_received>bytes_sent") is 1L, "persisted session and transfer");
    }

    using (var db = DatabaseSnapshot.Open(src, SqliteOpenMode.ReadWrite))
    using (var cmd = db.CreateCommand())
    {
        cmd.Execute("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; PRAGMA wal_checkpoint(TRUNCATE)");
        var mainHash = Hash(src);
        cmd.Execute("INSERT INTO observations VALUES('only in WAL'); UPDATE capture_runs SET confirmed_until_utc_ms=4 WHERE run_id=1");
        Check(mainHash == Hash(src) && new FileInfo(src + "-wal").Length > 0, "uncheckpointed commit");
        var delta = (await Exchange()).Pull.Transfers.Single(t => t.DatabaseId == id);
        Check(delta.Outcome == "replaced" && delta.Pages > 0 && delta.Pages < first.Transfers[0].Pages / 10, "incremental pages");
        using var copy = DatabaseSnapshot.Open(dst, SqliteOpenMode.ReadOnly);
        using var read = copy.CreateCommand();
        Check(read.Scalar("SELECT v FROM observations WHERE rowid=2") is "only in WAL", "committed WAL page arrived");
        Check(delta.Progress == new Progress(2, 4), "independent maxima across runs");
        Console.WriteLine($"PASS: new snapshot, clock samples, WAL delta {delta.Pages}/{first.Transfers[0].Pages} pages");
    }
    Update(a, id, "PRAGMA journal_mode=DELETE");
    var unchanged = await Exchange();
    Check(!unchanged.Pull.Transfers.Concat(unchanged.Offer.Transfers).Any(t => t.DatabaseId == id), "equal revision has no transfer");
    var other = Guid.NewGuid().ToString("N");
    Fixture(b, other, pageSize: 65536);
    var union = await Exchange();
    Check(union.Offer.Transfers.Any(t => t.DatabaseId == other && t.Direction == "push" && t.Outcome == "created") &&
        File.Exists(b.Store.Database("fixture", other)), "push retains original");
    var old = Hash(dst);
    Update(a, id, "UPDATE capture_runs SET confirmed_until_utc_ms=1, stopped_at_utc_ms=NULL");
    await Refused(id, "Older");
    Check(Hash(dst) == old, "older revision preserves target");

    var localId = Guid.NewGuid().ToString("N");
    Fixture(a, localId, hardware: host.HardwareUuid, platform: host.Platform, machineGuid: host.MachineGuid);
    var offeredBack = await Exchange();
    Check(!offeredBack.Pull.Transfers.Any(t => t.DatabaseId == localId), "own database offered back is skipped without a record");
    Check(!File.Exists(b.Store.Database("fixture", localId)), "local identity never installed");
    var pointed = b.Store.WritableDatabase("pointed");
    Fixture(a, pointed.DatabaseId);
    await Refused(pointed.DatabaseId, "pointer");
    Check(new FileInfo(pointed.Path).Length == 0 && !File.Exists(b.Store.Database("fixture", pointed.DatabaseId)), "all current pointers protected");

    Update(a, id, "UPDATE database_identity SET hardware_uuid='different'");
    await Refused(id, "identity");
    Check(Hash(dst) == old, "identity mismatch preserves target");
    Update(a, id, $"UPDATE database_identity SET hardware_uuid='{foreign}'; UPDATE capture_runs SET confirmed_until_utc_ms=10");
    File.WriteAllText(dst + "-wal", "");
    await Refused(id, "日志");
    Check(Hash(dst) == old, "journal protects target");
    File.Delete(dst + "-wal");
    Console.WriteLine("PASS: equal, union, older revision, both host and pointer exclusions, identity, destination journal");

    var bad = new Entry("../x", id, "windows", foreign, null, null, 0);
    var invalid = await Scripted(wire =>
    {
        wire.Send(Tag.Catalog, new[] { bad, bad with { Source = "fixture", DatabaseId = "../escape" } }, SyncJson.Default.EntryArray);
        wire.Expect(Tag.CatalogEnd);
        _ = wire.Receive(Tag.Catalog, SyncJson.Default.EntryArray);
        wire.Signal(Tag.CatalogEnd);
        wire.Expect(Tag.End);
        wire.Signal(Tag.End);
    });
    Completed(invalid);
    Check(invalid.Transfers is [{ Outcome: "refused" }, { Outcome: "refused" }] &&
        !Directory.Exists(Path.Combine(b.Store.Root, "x")) && !File.Exists(Path.Combine(b.Store.Observations("fixture"), "../escape.sqlite")), "invalid names");

    var interrupted = await Scripted(wire =>
    {
        var entry = Catalog.Read(a.Store).Single(e => e.DatabaseId == id);
        wire.Send(Tag.Catalog, new[] { entry }, SyncJson.Default.EntryArray);
        _ = wire.Receive(Tag.Request, SyncJson.Default.Request);
        wire.Send(Tag.Metadata, new Metadata(8192, 4096, "", entry.Progress), SyncJson.Default.Metadata);
        wire.Send(Tag.Block, new Block(0, ["different", "different"]), SyncJson.Default.Block);
        wire.Signal(Tag.HashesEnd);
        var pages = wire.Receive(Tag.Pages, SyncJson.Default.Int64Array);
        Check(pages.SequenceEqual(new long[] { 0, 1 }), "fixture requests both pages");
        wire.Write(Tag.Data, new byte[4096]);
    });
    Check(interrupted is { Outcome: "failed", Transfers: [{ Outcome: "failed", Pages: 1 }] } &&
        Hash(dst) == old && !File.Exists(dst + ".partial"), "interruption cleans partial and preserves target");

    var prod = Instance.Create(Path.Combine(temp.FullName, "prod"), "prod");
    var mismatch = await Pair(new SyncEngine(prod));
    Check(mismatch.Pull.Outcome == "refused" && mismatch.Offer.Outcome == "refused" &&
        mismatch.Pull.Samples.Count + mismatch.Pull.Transfers.Count + mismatch.Offer.Transfers.Count == 0, "instance mismatch");

    using (var stalled = new TcpClient())
    {
        await stalled.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
        var holding = server.Respond(await listener.AcceptTcpClientAsync(token), fast, token);
        var wire = new Wire(stalled, new Session("initiator", endpoint));
        _ = wire.Receive(Tag.Hello, SyncJson.Default.Hello);
        var busy = await Pair(client);
        Check(busy.Pull.Outcome == "busy" && busy.Offer.Outcome == "busy" && busy.Pull.Peer is null, "busy responder");
        Check((await server.Connect(endpoint, fast, token)).Outcome == "busy", "busy initiator");
        var child = await Process.RunAndCaptureTextAsync("dotnet",
            [typeof(SyncEngine).Assembly.Location, "--store", a.Store.Root, "now", "--peer", endpoint], token);
        using var report = JsonDocument.Parse(child.StandardOutput);
        Check(child.ExitStatus.ExitCode == 1 && report.RootElement[0].GetProperty("outcome").GetString() == "busy",
            "separate now process observes session lock");
        stalled.Close();
        _ = await holding;
    }
    Console.WriteLine("PASS: invalid names, interrupted page stream, instance mismatch and busy from both roles");

    await ResidentChecks();
    var rate = new RateLimiter(1_000_000);
    var watch = Stopwatch.StartNew();
    for (var left = 3_000_000; left > 0; left -= Snapshot.BlockSize) rate.Wait(Math.Min(left, Snapshot.BlockSize), token);
    Check(watch.Elapsed.TotalSeconds >= 2.5, "sender rate limit");
    var bulk = watch.Elapsed.TotalSeconds;
    // Pages go out 4 KiB at a time; each wait is shorter than the Windows timer tick.
    var paced = new RateLimiter(2_000_000);
    watch.Restart();
    for (var page = 0; page < 512; page++) paced.Wait(4096, token);
    Check(watch.Elapsed.TotalSeconds is >= 0.9 and <= 1.5, $"page-sized waits keep the rate ({watch.Elapsed.TotalSeconds:F2}s)");
    Console.WriteLine($"PASS: 3 MB at 1 MB/s took {bulk:F2}s; 2 MiB in pages at 2 MB/s took {watch.Elapsed.TotalSeconds:F2}s");
}
finally { temp.Delete(true); }

async Task ResidentChecks()
{
    var resident = Instance.Create(Path.Combine(temp.FullName, "resident"), "dev");
    var manual = Instance.Create(Path.Combine(temp.FullName, "manual"), "dev");
    Check(resident.SyncPort == 47821 && Instance.Open(Path.Combine(temp.FullName, "prod")).SyncPort == 47820,
        "default ports");
    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
    var watching = SyncService.Watch(resident, lifetime.Token, TimeSpan.FromMilliseconds(100));
    var path = resident.Store.CurrentDatabase("sync")!;
    try
    {
        var first = Read("SELECT confirmed_until_utc_ms FROM capture_runs");
        await Until(() => Read("SELECT confirmed_until_utc_ms FROM capture_runs") > first);
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var address = reservation.LocalEndpoint.ToString()!;
        reservation.Stop();
        Config($$"""{"listen":"{{address}}","peers":["{{endpoint}}"]}""");
        Completed(await server.Respond(await listener.AcceptTcpClientAsync(token), fast, token));
        await Until(() => Read("SELECT count(*) FROM sync_sessions WHERE role='initiator' AND outcome='completed'") == 1);
        Config("{");
        await Until(() => Read("SELECT count(*) FROM capture_read_failures WHERE scope='config'") > 0);

        File.WriteAllText(manual.Store.SyncConfig, $$"""{"peers":["{{address}}"]}""");
        using var output = new StringWriter();
        Check(await SyncService.Now(manual, null, output, token) == 0, "configured now");
        using var result = JsonDocument.Parse(output.ToString());
        Check(result.RootElement[0].GetProperty("outcome").GetString() == "completed" &&
            manual.Store.CurrentDatabase("sync") is null, "now report and no writer");
        await Until(() => Read("SELECT count(*) FROM sync_sessions WHERE role='responder' AND outcome='completed'") == 1);
        File.Delete(resident.Store.SyncConfig);
        var confirmed = Read("SELECT confirmed_until_utc_ms FROM capture_runs");
        await Until(() => Read("SELECT confirmed_until_utc_ms FROM capture_runs") > confirmed);
        using var failure = new StringWriter();
        Check(await SyncService.Now(manual, address, failure, token) == 1, "removing listener closes port");
        using var failed = JsonDocument.Parse(failure.ToString());
        Check(failed.RootElement[0].GetProperty("outcome").GetString() == "failed" &&
            Read("SELECT count(*) FROM sync_sessions WHERE role='initiator'") == 1, "no extra scheduled attempts");
        Console.WriteLine("PASS: idle heartbeat, reload, scheduled dial, invalid config keeps listener, manual JSON and exit codes");
    }
    finally
    {
        lifetime.Cancel();
        try { await watching; } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    long Read(string sql)
    {
        using var db = DatabaseSnapshot.Open(path, SqliteOpenMode.ReadOnly);
        using var cmd = db.CreateCommand();
        return (long)cmd.Scalar(sql)!;
    }
    void Config(string content)
    {
        File.WriteAllText(resident.Store.SyncConfig + ".tmp", content);
        AtomicFile.Replace(resident.Store.SyncConfig + ".tmp", resident.Store.SyncConfig);
    }
    async Task Until(Func<bool> condition)
    {
        while (!condition())
        {
            if (watching.IsCompleted) await watching;
            await Task.Delay(20, token);
        }
    }
}

async Task<(Session Pull, Session Offer)> Pair(SyncEngine initiator)
{
    var dialing = initiator.Connect(endpoint, fast, token);
    var receiving = server.Respond(await listener.AcceptTcpClientAsync(token), fast, token);
    return (await dialing, await receiving);
}

async Task<(Session Pull, Session Offer)> Exchange()
{
    var pair = await Pair(client);
    Completed(pair.Offer);
    Completed(pair.Pull);
    return pair;
}

async Task Refused(string databaseId, string reason)
{
    var pair = await Exchange();
    Check(pair.Pull.Transfers.Any(t => t.DatabaseId == databaseId && t.Outcome == "refused" &&
        t.Reason!.Contains(reason, StringComparison.OrdinalIgnoreCase)), "refusal: " + reason);
}

async Task<Session> Scripted(Action<Wire> action)
{
    var dialing = client.Connect(endpoint, fast, token);
    using (var socket = await listener.AcceptTcpClientAsync(token))
    {
        var wire = new Wire(socket, new Session("responder", endpoint));
        wire.Send(Tag.Hello, new Hello(1, "dev", "fixture", "test"), SyncJson.Default.Hello);
        _ = wire.Receive(Tag.Hello, SyncJson.Default.Hello);
        for (var i = 0; i < 5; i++)
        {
            var t = wire.Receive(Tag.Clock, SyncJson.Default.Clock);
            wire.Send(Tag.Clock, t, SyncJson.Default.Clock);
        }
        action(wire);
    }
    return await dialing;
}

void Fixture(Instance instance, string databaseId, int bytes = 32, string? hardware = foreign, string platform = "windows", string? machineGuid = null, int pageSize = 4096)
{
    Directory.CreateDirectory(instance.Store.Observations("fixture"));
    using var db = DatabaseSnapshot.Open(instance.Store.Database("fixture", databaseId), SqliteOpenMode.ReadWriteCreate);
    using var cmd = db.CreateCommand();
    cmd.Execute($"PRAGMA page_size={pageSize}");
    cmd.Execute("""
        CREATE TABLE database_identity(database_id TEXT,platform TEXT,hardware_uuid TEXT,machine_guid TEXT);
        CREATE TABLE capture_runs(run_id INTEGER PRIMARY KEY,stopped_at_utc_ms INTEGER,confirmed_until_utc_ms INTEGER);
        CREATE TABLE observations(v);
        INSERT INTO database_identity VALUES($p0,$p1,$p2,$p3);
        INSERT INTO capture_runs VALUES(1,NULL,1),(2,2,NULL);
        INSERT INTO observations VALUES(randomblob($p4));
        """, databaseId, platform, hardware, machineGuid, bytes);
}

static void Update(Instance instance, string id, string sql)
{
    using var db = DatabaseSnapshot.Open(instance.Store.Database("fixture", id), SqliteOpenMode.ReadWrite);
    using var cmd = db.CreateCommand();
    cmd.Execute(sql);
}

static string Hash(string path)
{
    // SQLite may still hold the file for writing; Windows refuses a read-only share against that handle.
    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    return Convert.ToHexString(SHA256.HashData(file));
}

static void Completed(Session s) => Check(s.Outcome == "completed", $"{s.Role}: {s.Outcome}: {s.Error}");
static void Check(bool valid, string message) { if (!valid) throw new Exception(message); }
