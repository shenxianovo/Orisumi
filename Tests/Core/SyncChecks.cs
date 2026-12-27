using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Collectors.Sync;
using Orisumi.Core;

internal static class SyncChecks
{
    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-sync-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var fast = new SyncConfig(BytesPerSecond: 100_000_000);
        var a = Instance.Create(Path.Combine(temp.FullName, "A"), "dev");
        var b = Instance.Create(Path.Combine(temp.FullName, "B"), "dev");
        var server = new SyncEngine(a);
        var client = new SyncEngine(b);
        var host = HostIdentity.Read();
        const string foreign = "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE";
        var (id, src) = Fixture(a, ClaudeSchema.Schema, false);
        var dst = Path.Combine(b.Store.Root, Path.GetRelativePath(a.Store.Root, src));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = listener.LocalEndpoint.ToString()!;
        try
        {
            var (first, sender) = await Exchange();
            Check(first.Transfers is [{ Outcome: "created", Direction: "pull", Mode: "hot_pages" }] && sender.Transfers.Count == 0, "new snapshot");
            Check(SegmentChecker.Check(dst).Valid, "valid snapshot");
            using (var writer = new SegmentStreamWriter(b.Store.Root, SyncSchema.Schema, "test"))
            {
                first.Record(writer);
                Check(SegmentChecker.Check(writer.CurrentPath).Valid, "valid recorded session");
                using var db = DatabaseSnapshot.Open(writer.CurrentPath, SqliteOpenMode.ReadOnly);
                using var cmd = db.CreateCommand();
                Check(cmd.Scalar("SELECT count(*) FROM clock_sample JOIN session USING(session_id) WHERE local_sent_us<=local_received_us") is 5L &&
                    cmd.Scalar("SELECT count(*) FROM transfer JOIN session USING(session_id) WHERE transfer.outcome='created'") is 1L, "session joins");
                Check(cmd.Scalar("SELECT progress_write_version FROM transfer") is long version &&
                    version == first.Transfers.Single().Progress!.WriteVersion, "transfer records the snapshot write version");
                Check(cmd.Scalar("SELECT peer_identity FROM session") is string peer && peer == SyncEngine.Collector.Identity, "the peer's identity is recorded");
            }

            using (var db = DatabaseSnapshot.Open(src, SqliteOpenMode.ReadWrite))
            using (var cmd = db.CreateCommand())
            {
                cmd.Execute("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; PRAGMA wal_checkpoint(TRUNCATE)");
                var mainHash = Hash(src);
                cmd.Execute("""
                    BEGIN;
                    UPDATE _runs SET confirmed_until_at=9999999999999,config_json='WAL';
                    UPDATE _segment SET write_version=write_version+1;
                    COMMIT;
                    """);
                Check(mainHash == Hash(src) && new FileInfo(src + "-wal").Length > 0, "uncheckpointed commit");
                var delta = (await Exchange()).Pull.Transfers.Single(t => t.StreamId == id);
                Check(delta.Outcome == "replaced" && delta.Pages > 0 && delta.Pages < first.Transfers[0].Pages, "incremental pages");
                using var copy = DatabaseSnapshot.OpenStandalone(dst);
                using var read = copy.CreateCommand();
                Check(read.Scalar("SELECT config_json FROM _runs") is "WAL", "committed WAL page arrived");
            }
            var entry = Catalog.Read(a.Store).Single(e => e.StreamId == id);
            var old = Hash(dst);
            var interrupted = await Scripted(wire =>
            {
                var newer = entry with { Progress = entry.Progress with { WriteVersion = entry.Progress.WriteVersion + 1 } };
                wire.Send(Tag.Catalog, new[] { newer }, SyncJson.Default.EntryArray);
                _ = wire.Receive(Tag.Request, SyncJson.Default.Request);
                wire.Send(Tag.Metadata, new Metadata(8192, 4096, "", false, newer.Progress), SyncJson.Default.Metadata);
                wire.Send(Tag.Block, new Block(0, ["different", "different"]), SyncJson.Default.Block);
                wire.Signal(Tag.HashesEnd);
                _ = wire.Receive(Tag.Pages, SyncJson.Default.Int64Array);
                wire.Write(Tag.Data, new byte[4096]);
            });
            Check(interrupted.Outcome == "failed" && Hash(dst) == old && !File.Exists(dst + ".partial"), "interruption cleans partial");

            Seal(src);
            var sealedPull = (await Exchange()).Pull.Transfers.Single(t => t.StreamId == id);
            Check(sealedPull is { Mode: "sealed_zstd", Outcome: "replaced", Pages: 0, PayloadBytes: > 0 } &&
                new FileInfo(dst).IsReadOnly && Hash(src) == Hash(dst), "hot to canonical sealed bytes");
            Check(!(await Exchange()).Pull.Transfers.Any(t => t.StreamId == id), "equal seal is silent");
            var sealedHash = Hash(dst);
            Store.SetReadOnly(src, false);
            Update(src, "UPDATE _runs SET config_json='conflict'");
            Store.SetReadOnly(src, true);
            await Refused(id, "digest mismatch");
            Check(Hash(dst) == sealedHash, "conflict preserves target");

            var name = SegmentFileName.Parse(Path.GetFileName(src))!.Value;
            var revised = new SegmentFileName(name.SegmentNo, name.Month, 2);
            var next = a.Store.SegmentFile("facts", "claude", id, revised);
            File.Copy(src, next);
            Store.SetReadOnly(next, false);
            Update(next, "UPDATE _segment SET revision=2");
            Store.SetReadOnly(next, true);
            var upgraded = (await Exchange()).Pull.Transfers.Single(t => t.StreamId == id);
            var archive = b.Store.SupersededSegmentFile("facts", "claude", id, name);
            var copy2 = b.Store.SegmentFile("facts", "claude", id, revised);
            Check(upgraded.Outcome == "superseded" && Hash(archive) == sealedHash && !File.Exists(dst) &&
                new FileInfo(copy2).IsReadOnly && Hash(copy2) == Hash(next), "revision archive");

            // A manual contract migration can leave the superseded r1 beside the active r2.
            File.Copy(archive, dst);
            Store.SetReadOnly(dst, false);
            Update(dst, "DROP TABLE _confirmed; ALTER TABLE _segment DROP COLUMN write_version; UPDATE _segment SET contract_version=4");
            Store.SetReadOnly(dst, true);
            Check(!(await Exchange()).Pull.Transfers.Any(t => t.StreamId == id) && Hash(copy2) == Hash(next),
                "sync ignores a superseded revision that predates field confirmation");
            var third = a.Store.SegmentFile("facts", "claude", id, new(name.SegmentNo, name.Month, 3));
            File.Copy(next, third);
            Store.SetReadOnly(third, false);
            Update(third, "UPDATE _segment SET revision=3");
            Store.SetReadOnly(third, true);
            File.WriteAllBytes(dst + "-journal", []);
            await Refused(id, "SQLite");
            Check(File.Exists(dst) && File.Exists(copy2), "unsafe superseded files cannot be archived");
            File.Delete(dst + "-journal");
            Check((await Exchange()).Pull.Transfers.Single(t => t.StreamId == id).Outcome == "superseded",
                "safe older revisions can be archived without reading their schema");

            void RefusalFor(Entry offer, string reason)
            {
                try { Catalog.Want(b.Store, host, fast, offer, 0); throw new Exception("unexpectedly accepted " + offer); }
                catch (Refusal e) when (e.Message.Contains(reason, StringComparison.OrdinalIgnoreCase)) { }
            }
            RefusalFor(entry, "Older revision");
            RefusalFor(entry with { HardwareUuid = Guid.NewGuid().ToString() }, "identity");
            foreach (var invalid in new[] { entry with { Source = "../x" }, entry with { StreamId = "../escape" },
                entry with { Month = "2000-13" }, entry with { Category = "archive" }, entry with { Revision = 0 },
                entry with { SegmentNo = 1000000 } }) RefusalFor(invalid, "Invalid");
            Check(!Catalog.Want(b.Store, host, fast, entry with { Platform = host.Platform, HardwareUuid = host.HardwareUuid,
                MachineGuid = host.MachineGuid }, 0), "own stream silently skipped");
            RefusalFor(entry with { StreamId = b.Store.ReadSegmentStreamId("facts", "sync")! }, "pointer");

            var linked = new Store(Path.Combine(temp.FullName, "linked") + Path.DirectorySeparatorChar);
            Directory.CreateDirectory(linked.Root);
            Directory.CreateSymbolicLink(linked.FactsRoot, a.Store.FactsRoot);
            try
            {
                Check(Catalog.Read(linked).Length == 0, "linked facts are skipped without aborting catalog read");
                try { Catalog.Want(linked, host, fast, entry, 0); throw new Exception("accepted linked destination"); }
                catch (Refusal) { }
            }
            finally { Directory.Delete(linked.FactsRoot); }
            // Neither fact sequence nor write version may move backwards within a hot revision.
            var (newerHotId, newerHotPath) = Fixture(b, ClaudeSchema.Schema, false);
            Update(newerHotPath, "UPDATE _segment SET seq_max=500,write_version=50; UPDATE _runs SET confirmed_until_at=5000");
            var localHot = Catalog.Read(b.Store).Single(e => e.StreamId == newerHotId);
            var sealedOffer = localHot with { Sealed = true, Sha256 = Catalog.Digest(newerHotPath) };
            RefusalFor(sealedOffer with { Progress = new(2, 501, 5001, 49) }, "Older revision");
            foreach (var offer in new[] { localHot, sealedOffer })
            {
                var fewerFacts = offer with { Progress = new(2, 499, 5001, 51) };
                RefusalFor(fewerFacts, "Older revision");
                Check(Catalog.Want(b.Store, host, fast, fewerFacts with { Revision = 2 }, 0), "a new revision may have fewer facts");
            }
            foreach (var invalidConfig in new[] { """{"sources":["../escape"]}""", """{"since_days":0}""" })
            {
                File.WriteAllText(b.Store.SyncConfig, invalidConfig);
                try { SyncConfig.Read(b); throw new Exception("invalid subscription accepted"); }
                catch (InvalidDataException) { }
            }
            File.Delete(b.Store.SyncConfig);

            var (statement, _) = Fixture(a, StatementsSchema.Schema, true);
            var (reading, _) = Fixture(a, new StreamSchema("readings", "test", []), true);
            var (ignored, _) = Fixture(a, BrowserSchema.Schema, true);
            var (hot, _) = Fixture(a, CodexSchema.Schema, false);
            var fresh = Instance.Create(Path.Combine(temp.FullName, "filtered"), "dev");
            var filtered = await Pair(new SyncEngine(fresh), fast with { Sources = ["test", "codex"], SinceDays = 1 });
            Completed(filtered.Pull);
            Check(filtered.Pull.Transfers.Select(t => t.StreamId).ToHashSet().SetEquals([statement, hot]), "old sealed filtered; statements and hot retained");
            var readings = await Pair(new SyncEngine(fresh), fast with { Sources = ["readings"] });
            Completed(readings.Pull);
            Check(readings.Pull.Transfers is [{ StreamId: var rid }] && rid == reading && !fresh.Store.FactStreams("browser").Contains(ignored),
                "reading subscription and facts whitelist");

            var sendOnly = Instance.Create(Path.Combine(temp.FullName, "send-only"), "dev");
            var (own, ownPath) = Fixture(sendOnly, AndroidSchema.Schema, false);
            Update(ownPath, "UPDATE _segment SET platform='android', hardware_uuid='fedcba9876543210'");
            var sent = await Pair(new SyncEngine(sendOnly), fast with { Sources = [] });
            Completed(sent.Pull);
            Completed(sent.Offer);
            Check(sent.Pull.Transfers.Count == 0 && sent.Offer.Transfers.Any(t => t.StreamId == own && t.Outcome == "created") && a.Store.FactStreams("android").Contains(own)
                && !Directory.Exists(Path.Combine(sendOnly.Store.Root, "statements")) && !sendOnly.Store.FactStreams("codex").Any(), "an empty source list sends without receiving anything, statements included");

            var (phoneId, phonePath) = Fixture(a, AndroidSchema.Schema, false);
            Update(phonePath, "UPDATE _segment SET platform='android', hardware_uuid='123456789abcdef0'");
            Check(await PeerSync.Run(fresh, SyncConfig.Read(fresh), token) is []
                && !fresh.Store.FactStreams("sync").Any(), "no peers by default");
            (fast with { Peers = [endpoint], Sources = ["android"] }).Save(fresh);
            try { new SyncConfig(Peers: ["invalid/peer"]).Save(fresh); throw new Exception("saved invalid peer"); }
            catch (InvalidDataException) { }
            var phoneRound = PeerSync.Run(fresh, SyncConfig.Read(fresh), token);
            Completed(await server.Respond(await listener.AcceptTcpClientAsync(token), fast, token));
            Check(await phoneRound is [{ Outcome: "completed", Reached: true, Records: 0, Bytes: > 0 }] && fresh.Store.FactStreams("android").Contains(phoneId)
                && fresh.Store.FactStreams("sync").Any(), "persisted peer, source subscription and recorded outbound round");
            new SyncConfig(Peers: []).Save(fresh);
            Check(await PeerSync.Run(fresh, SyncConfig.Read(fresh), token) is [], "disabled peer");

            // What the phone shows of a round: records the peer did not have, and how far it has got.
            async Task<(PeerResult Result, List<SyncProgress> Seen)> Send(long rate = 100_000_000)
            {
                var seen = new List<SyncProgress>();
                var round = PeerSync.Run(sendOnly, fast with { BytesPerSecond = rate, Peers = [endpoint], Sources = [] }, token, seen.Add);
                Completed(await server.Respond(await listener.AcceptTcpClientAsync(token), fast, token));
                return ((await round).Single(), seen);
            }
            void Add(int records) => Update(ownPath, $"""
                WITH RECURSIVE more(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM more WHERE n<{records})
                INSERT INTO _coverage(seq,run,scope,mode,start_at,end_at,evidence,detail)
                SELECT (SELECT max(seq) FROM _coverage)+n,1,'test','snapshot',1000,1000,'complete',hex(randomblob(500)) FROM more;
                UPDATE _segment SET seq_max=(SELECT max(seq) FROM _coverage),write_version=write_version+1;
                """);
            Check((await Send()).Result is { Outcome: "completed", Records: 0 }, "nothing new but the log of the rounds");
            Add(300);
            var (slow, steps) = await Send(200_000);
            Check(slow is { Outcome: "completed", Records: 300, Bytes: > 300_000, Milliseconds: > 1000 }, "new records are counted: " + slow);
            var sending = steps.Where(s => s.Stage == SyncStage.Sending).ToArray();
            Check(sending.Length > 3 && sending.All(s => s.Records == 300) && sending.Zip(sending.Skip(1)).All(p => p.First.Fraction <= p.Second.Fraction && p.First.Bytes <= p.Second.Bytes)
                && sending[^1].Fraction is > 0.5 and <= 1 && sending[^1].BytesPerSecond is > 100_000 and < 400_000, "progress of a slow round: " + string.Join('\n', sending.AsEnumerable()));
            Add(20);
            Seal(ownPath);
            Check((await Send()).Result is { Outcome: "completed", Records: 20 }, "a sealed segment is sent whole and counts only what is new");
            var unwanted = PeerSync.Run(sendOnly, fast with { Peers = [endpoint], Sources = [] }, token);
            Completed(await server.Respond(await listener.AcceptTcpClientAsync(token), fast with { Sources = ["codex"] }, token));
            Check((await unwanted).Single() is { Outcome: "refused", Error: "Not subscribed to android", Records: 0 }, "a computer that leaves the phone out says so");
            using (var output = new StringWriter())
            {
                var now = SyncService.Now(sendOnly, endpoint, output, token);
                Completed(await server.Respond(await listener.AcceptTcpClientAsync(token), fast with { Sources = ["codex"], Share = false }, token));
                var exit = await now;
                using var report = JsonDocument.Parse(output.ToString());
                Check(report.RootElement[0].GetProperty("outcome").GetString() == "completed" &&
                    report.RootElement[0].GetProperty("refused").GetString() == "Not subscribed to android" &&
                    report.RootElement[0].GetProperty("transfers").GetArrayLength() == 0 && exit == 1,
                    "sync now fails when the peer declines a segment before requesting transfers");
            }

            var late = Instance.Create(Path.Combine(temp.FullName, "late"), "dev");
            Update(Fixture(late, AndroidSchema.Schema, false).Path, """
                UPDATE _coverage SET seq=1001; UPDATE _segment SET seq_min=1001, seq_max=1001, platform='android', hardware_uuid='00000000deadbeef'
                """);
            var skipped = PeerSync.Run(late, fast with { Peers = [endpoint], Sources = [] }, token);
            Completed(await server.Respond(await listener.AcceptTcpClientAsync(token), fast, token));
            Check((await skipped).Single() is { Outcome: "completed", Records: 1 }, "segments the computer never got are not counted");

            var rejecting = PeerSync.Run(sendOnly, fast with { Peers = [endpoint], Sources = [] }, token);
            using (var socket = await listener.AcceptTcpClientAsync(token))
            {
                var wire = Greet(socket);
                wire.Send(Tag.Catalog, [], SyncJson.Default.EntryArray);
                _ = wire.Receive(Tag.CatalogEnd, SyncJson.Default.CatalogEnd);
                var offered = wire.Receive(Tag.Catalog, SyncJson.Default.EntryArray);
                void Answer(string source, Tag last, Action reply)
                {
                    wire.Send(Tag.Request, new Request(Array.FindIndex(offered, e => e.Source == source), [], 0), SyncJson.Default.Request);
                    Tag tag;
                    do
                    {
                        tag = wire.ReadHeader(out var length);
                        wire.Read(new byte[length]);
                    } while (tag != last);
                    reply();
                }
                Answer("android", Tag.DataEnd, () => wire.Send(Tag.Rejected, new Fault("refused", "no room"), SyncJson.Default.Fault));
                Answer("sync", Tag.HashesEnd, () => wire.Signal(Tag.Stored));
                wire.Send(Tag.CatalogEnd, new CatalogEnd(), SyncJson.Default.CatalogEnd);
                wire.Expect(Tag.End);
                wire.Signal(Tag.End);
                Check((await rejecting).Single() is { Outcome: "refused", Error: "no room", Records: 0 }, "a segment turned away is not counted by the next one");
            }
            using (var called = new CancellationTokenSource())
            {
                called.Cancel();
                Check(await PeerSync.Run(sendOnly, fast with { Peers = [endpoint, endpoint], Sources = [] }, called.Token) is [{ Outcome: "stopped" }], "a round called off");
            }
            Check((await PeerSync.Run(sendOnly, fast with { Peers = ["127.0.0.1:1"], Sources = [] }, token)).Single() is { Outcome: "failed", Reached: false, Records: 0, Bytes: 0 }, "a peer that is not there");

            // Without a valid count of what the receiver holds nothing goes out.
            foreach (var have in new[] { "", ""","have":null""", ""","have":-1""", ""","have":"0" """, ""","have":1.5""" })
            {
                var seen = new List<SyncProgress>();
                var asked = PeerSync.Run(sendOnly, fast with { Peers = [endpoint], Sources = [] }, token, seen.Add);
                using var socket = await listener.AcceptTcpClientAsync(token);
                var wire = Greet(socket);
                wire.Send(Tag.Catalog, [], SyncJson.Default.EntryArray);
                _ = wire.Receive(Tag.CatalogEnd, SyncJson.Default.CatalogEnd);
                Check(wire.Receive(Tag.Catalog, SyncJson.Default.EntryArray).Length > 0, "something is offered");
                wire.Write(Tag.Request, Encoding.UTF8.GetBytes($$"""{"entry_index":0,"blocks":[]{{have}}}"""));
                try { _ = wire.ReadHeader(out _); throw new Exception("a request was answered with" + have); }
                catch (PeerError error) when (error.Outcome == "failed") { }
                Check((await asked).Single() is { Outcome: "failed", Reached: true, Records: 0, SendingMilliseconds: 0 }
                    && seen.All(s => s.Stage != SyncStage.Sending && s.Records == 0), "an invalid request sends and counts nothing:" + have);
            }

            var wrongProtocol = client.Connect(endpoint, fast, token);
            using (var wrong = await listener.AcceptTcpClientAsync(token))
            {
                var wire = new Wire(wrong, new Session("responder", endpoint));
                wire.Send(Tag.Hello, new Hello(3, "dev", "other", "test", SegmentContract.Version), SyncJson.Default.Hello);
                Check(wire.Receive(Tag.Hello, SyncJson.Default.Hello).Protocol == 4, "new handshake advertises protocol 4");
            }
            Check(await wrongProtocol is { Outcome: "refused", Error: "Protocol mismatch", Samples.Count: 0, Transfers.Count: 0 },
                "protocol 3 refused before clock and catalog");
            {
                var incomplete = client.Connect(endpoint, fast, token);
                using var socket = await listener.AcceptTcpClientAsync(token);
                var wire = new Wire(socket, new Session("responder", endpoint));
                wire.Send(Tag.Hello, new Hello(Hello.CurrentProtocol, "dev", "other", "", SegmentContract.Version), SyncJson.Default.Hello);
                Check(wire.Receive(Tag.Hello, SyncJson.Default.Hello).Identity is { Length: > 0 }, "identity advertised");
                Check(await incomplete is { Outcome: "refused", Error: "Missing peer identity", Samples.Count: 0, Transfers.Count: 0 },
                    "protocol 4 requires a peer identity");
            }
            {
                var incompatible = client.Connect(endpoint, fast, token);
                using var socket = await listener.AcceptTcpClientAsync(token);
                var wire = new Wire(socket, new Session("responder", endpoint));
                wire.Send(Tag.Hello, new Hello(Hello.CurrentProtocol, "dev", "other", "test", SegmentContract.Version + 1), SyncJson.Default.Hello);
                Check(wire.Receive(Tag.Hello, SyncJson.Default.Hello).Contract == SegmentContract.Version, "contract advertised");
                Check(await incompatible is { Outcome: "refused", Error: "Segment contract mismatch", Samples.Count: 0, Transfers.Count: 0 },
                    "wrong contract is refused before clock and catalog");
            }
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
                var cli = Path.GetFullPath("Host/Cli/bin/Debug/net11.0/orisumi.dll");
                var child = await Process.RunAndCaptureTextAsync("dotnet",
                    [cli, "--store", a.Store.Root, "sync", "now", "--peer", endpoint], token);
                using var report = JsonDocument.Parse(child.StandardOutput);
                Check(child.ExitStatus.ExitCode == 1 && report.RootElement[0].GetProperty("outcome").GetString() == "busy",
                    "separate now process observes session lock");
                using var timed = new StringWriter();
                var clock = Stopwatch.StartNew();
                Check(await SyncService.Now(a, endpoint, timed, token, wait: true, waitTimeout: TimeSpan.FromMilliseconds(350)) == 1 &&
                    clock.ElapsedMilliseconds >= 300, "now --wait honors the lock timeout");
                using var expired = JsonDocument.Parse(timed.ToString());
                Check(expired.RootElement[0].GetProperty("outcome").GetString() == "busy", "timeout preserves busy");
                var manual = Instance.Create(Path.Combine(temp.FullName, "wait"), "dev");
                var waiting = Process.RunAndCaptureTextAsync("dotnet",
                    [cli, "--store", manual.Store.Root, "sync", "now", "--peer", endpoint, "--wait"], token);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                Check((await server.Respond(await listener.AcceptTcpClientAsync(deadline.Token), fast, token)).Outcome == "busy",
                    "now --wait first sees the busy responder");
                stalled.Close();
                _ = await holding;
                Check((await server.Respond(await listener.AcceptTcpClientAsync(deadline.Token), fast with { Share = false }, token)).Outcome == "completed",
                    "now --wait reconnects after the first session ends");
                var retried = await waiting;
                using var final = JsonDocument.Parse(retried.StandardOutput);
                Check(retried.ExitStatus.ExitCode == 0 && final.RootElement.GetArrayLength() == 1 &&
                    final.RootElement[0].GetProperty("outcome").GetString() == "completed", "only final outcome is reported");
            }
            Console.WriteLine("PASS: invalid names, interrupted page stream, instance mismatch and busy from both roles");

            await ConfirmationChecks();
            await ShareChecks();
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
        finally { DeleteFixture(temp); }

        async Task ConfirmationChecks()
        {
            var source = Instance.Create(Path.Combine(temp.FullName, "confirm-source"), "dev");
            var sink = Instance.Create(Path.Combine(temp.FullName, "confirm-sink"), "dev");
            var sender = new SyncEngine(source);
            var receiver = new SyncEngine(sink);
            async Task<(Session Pull, Session Offer)> Pull()
            {
                var dialing = receiver.Connect(endpoint, fast with { Share = false }, token);
                var offer = await sender.Respond(await listener.AcceptTcpClientAsync(token), fast, token);
                var pull = await dialing;
                Completed(offer);
                Completed(pull);
                return (pull, offer);
            }

            string path;
            using (var chrome = new SegmentStreamWriter(source.Store.Root, XSchema.Schema, "test", "chrome", clockUtcMs: () => 1000))
            using (var edge = new SegmentStreamWriter(source.Store.Root, XSchema.Schema, "test", "edge", clockUtcMs: () => 5000))
            {
                path = chrome.CurrentPath;
                Update(path, $"UPDATE _segment SET platform='windows',hardware_uuid='{foreign}',machine_guid=NULL");
                chrome.Run(r => r.WriteState("engagement", "1/2", "set", 1000, null,
                    new Dictionary<string, object?> { ["account"] = "1", ["post_id"] = "2", ["liked"] = 1L }));
                void Confirm(long at) => chrome.Run(r =>
                {
                    r.ConfirmField("engagement", "1/2", "liked", at - 1, at);
                    return true;
                }, confirm: false);
                Confirm(2000);
                edge.Run(_ => true);
                var first = await Pull();
                var before = first.Pull.Transfers.Single().Progress!;
                Check(before is { Run: 2, Seq: 1, AtUtcMs: 5000 } && first.Offer.Sent == 1, "second run owns the maximum timestamp");

                Confirm(3000);
                var second = await Pull();
                var transfer = second.Pull.Transfers.Single();
                Check(transfer is { Mode: "hot_pages", Outcome: "replaced", Pages: > 0 } && second.Offer.Sent == 0 &&
                    transfer.Progress == (before with { WriteVersion = before.WriteVersion + 1 }),
                    "in-place confirmation pulls changed pages without counting new facts");
                using var copy = DatabaseSnapshot.OpenStandalone(sink.Store.LatestSegments("facts", "x", chrome.StreamId).Single().Path);
                using var read = copy.CreateCommand();
                Check(read.Scalar("SELECT observed_at FROM _confirmed WHERE field='liked' AND requested_at=2999 AND confirmed_run=1") is 3000L,
                    "updated confirmation arrived from the older run");
                Check((await Pull()).Pull.Transfers.Count == 0, "unchanged write version is silent");
            }

            // Isolate the confirmation from the redundant upper bound maintained by the writer.
            Update(path, "UPDATE _segment SET observed_time_max=1000");
            Seal(path);
            var sealedEntry = Catalog.Read(source.Store).Single();
            var recent = fast with { SinceDays = 1 };
            Check(sealedEntry.MaxTimeMs == 3000 && Catalog.Want(sink.Store, host, recent, sealedEntry, 86_400_000L + 3000) &&
                !Catalog.Want(sink.Store, host, recent, sealedEntry, 86_400_000L + 3001),
                "since_days includes the last confirmation at the cutoff");
            Console.WriteLine("PASS: confirmation-only delta across overlapping runs and sealed confirmation cutoff");
        }

        async Task ShareChecks()
        {
            var sink = Instance.Create(Path.Combine(temp.FullName, "sink"), "dev");
            var desktop = Instance.Create(Path.Combine(temp.FullName, "desktop"), "dev");
            var (local, _) = Fixture(sink, CodexSchema.Schema, false);
            var (phone, _) = Fixture(desktop, AndroidSchema.Schema, false);
            var (statement, _) = Fixture(desktop, StatementsSchema.Schema, true);
            var (reading, _) = Fixture(desktop, new StreamSchema("readings", "test", []), true);
            File.WriteAllText(desktop.Store.SyncConfig, """{"peers":[]}""");
            Check(SyncConfig.Read(desktop).Share, "omitting share preserves bidirectional sync");
            foreach (var invalid in new[] { """{"share":"false"}""", """{"shared":false}""", """{"Share":false}""" })
            {
                File.WriteAllText(sink.Store.SyncConfig, invalid);
                try { SyncConfig.Read(sink); throw new Exception($"invalid sharing setting accepted: {invalid}"); }
                catch (JsonException) { }
            }
            File.WriteAllText(sink.Store.SyncConfig, """{"share":false}""");
            SyncConfig.Read(sink).Save(sink);
            var config = SyncConfig.Read(sink);
            Check(!config.Share, "share survives saving and reloading sync.json");
            var dialing = new SyncEngine(sink).Connect(endpoint, config, token);
            var peer = await new SyncEngine(desktop).Respond(await listener.AcceptTcpClientAsync(token), fast, token);
            var received = await dialing;
            Completed(received);
            Completed(peer);
            Check(received.Transfers.Select(t => t.StreamId).ToHashSet().SetEquals([phone, statement, reading]),
                "a receive-only initiator pulls all three categories");
            Check(peer.Transfers.Count == 0 && !desktop.Store.FactStreams("codex").Contains(local),
                "a receive-only initiator does not push its own segments");

            var remote = Instance.Create(Path.Combine(temp.FullName, "remote"), "dev");
            var (next, _) = Fixture(remote, BrowserSchema.Schema, true);
            var pulling = new SyncEngine(remote).Connect(endpoint, fast, token);
            var accepted = await new SyncEngine(sink).Respond(await listener.AcceptTcpClientAsync(token), config, token);
            var pushed = await pulling;
            Completed(accepted);
            Completed(pushed);
            Check(accepted.Transfers is [{ Direction: "push", StreamId: var id }] && id == next &&
                pushed.Transfers.Count == 0 && Catalog.Read(remote.Store).Length == 1,
                "a receive-only responder accepts pushes without sharing local or replicated segments");

            Fixture(remote, ClaudeSchema.Schema, false);
            var blocked = new SyncEngine(sink).Connect(endpoint, config with { Sources = [] }, token);
            using (var socket = await listener.AcceptTcpClientAsync(token))
            {
                var wire = Greet(socket);
                wire.Send(Tag.Catalog, Catalog.Read(remote.Store), SyncJson.Default.EntryArray);
                _ = wire.Receive(Tag.CatalogEnd, SyncJson.Default.CatalogEnd);
                Check(wire.Receive(Tag.Catalog, SyncJson.Default.EntryArray).Length == 0, "no segment metadata is offered");
                wire.Send(Tag.Request, new Request(0, [], 0), SyncJson.Default.Request);
                try { _ = wire.ReadHeader(out _); throw new Exception("unexpected response to an unoffered request"); }
                catch (PeerError error) when (error.Message == "Database was not offered") { }
            }
            Check((await blocked).Outcome == "failed", "an unoffered index cannot send any pages");
            Console.WriteLine("PASS: share setting, receive-only in both roles, empty catalog and unoffered requests");
        }

        async Task ResidentChecks()
        {
            var resident = Instance.Create(Path.Combine(temp.FullName, "resident"), "dev");
            var manual = Instance.Create(Path.Combine(temp.FullName, "manual"), "dev");
            var (privateId, _) = Fixture(resident, BrowserSchema.Schema, false);
            Check(resident.SyncPort == 47821 && Instance.Open(Path.Combine(temp.FullName, "prod")).SyncPort == 47820,
                "default ports");
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var watching = SyncService.Watch(resident, lifetime.Token, TimeSpan.FromMilliseconds(100));
            var path = resident.Store.LatestSegments("facts", "sync", resident.Store.ReadSegmentStreamId("facts", "sync")!).Single().Path;
            try
            {
                await Reloaded();
                using var reservation = new TcpListener(IPAddress.Loopback, 0);
                reservation.Start();
                var address = reservation.LocalEndpoint.ToString()!;
                using var firstPeer = new TcpListener(IPAddress.Loopback, 0);
                firstPeer.Start();
                reservation.Stop();
                Config($$"""{"listen":"{{address}}","peers":["{{firstPeer.LocalEndpoint}}","{{endpoint}}"]}""");
                // Hold the first connection while the next peer's permission changes.
                using var pending = await firstPeer.AcceptTcpClientAsync(token);
                Config($$"""{"listen":"{{address}}","peers":["{{firstPeer.LocalEndpoint}}","{{endpoint}}"],"share":false}""");
                await Reloaded();
                Completed(await server.Respond(pending, fast with { Sources = [] }, token));
                Completed(await server.Respond(await listener.AcceptTcpClientAsync(token), fast, token));
                await Until(() => Read("SELECT count(*) FROM session WHERE role='initiator' AND outcome='completed'") == 2);
                Check(!a.Store.FactStreams("browser").Contains(privateId), "a scheduled dial respects share");
                Config("""{"share":null}""");
                await Until(() => Read("SELECT count(*) FROM _coverage WHERE scope='config'") > 0);

                var (manualId, _) = Fixture(manual, AndroidSchema.Schema, false);
                File.WriteAllText(manual.Store.SyncConfig, $$"""{"peers":["{{address}}"],"share":false}""");
                using var output = new StringWriter();
                Check(await SyncService.Now(manual, null, output, token) == 0, "configured now");
                using var result = JsonDocument.Parse(output.ToString());
                Check(result.RootElement[0].GetProperty("outcome").GetString() == "completed" &&
                    !Directory.Exists(Path.Combine(manual.Store.FactsRoot, "sync")) &&
                    !manual.Store.FactStreams("browser").Contains(privateId) && !resident.Store.FactStreams("android").Contains(manualId),
                    "invalid reload keeps share disabled, and sync now honors its own share setting");
                await Until(() => Read("SELECT count(*) FROM session WHERE role='responder' AND outcome='completed'") == 1);
                var listening = $$"""{"listen":"{{address}}"}""";
                Config(listening);
                await Reloaded();
                Check(await SyncService.Now(manual, address, output, token) == 0 &&
                    manual.Store.FactStreams("browser").Contains(privateId) && !resident.Store.FactStreams("android").Contains(manualId),
                    "the same listener resumes sharing on reload, --peer still honors share");
                await Until(() => Read("SELECT count(*) FROM session WHERE role='responder' AND outcome='completed'") == 2);
                var (hidden, _) = Fixture(resident, CodexSchema.Schema, false);
                var errors = Read("SELECT count(*) FROM _coverage WHERE scope='config'");
                Config($$"""{"listen":"{{firstPeer.LocalEndpoint}}","share":false}""");
                await Until(() => Read("SELECT count(*) FROM _coverage WHERE scope='config'") > errors);
                new SyncConfig().Save(manual);
                Check(await SyncService.Now(manual, address, output, token) == 0 &&
                    !manual.Store.FactStreams("codex").Contains(hidden) && resident.Store.FactStreams("android").Contains(manualId),
                    "a failed rebind keeps the old listener receiving without sharing");
                await Until(() => Read("SELECT count(*) FROM session WHERE role='responder' AND outcome='completed'") == 3);
                Config(listening);
                await Reloaded();
                Check(await SyncService.Now(manual, address, output, token) == 0 && manual.Store.FactStreams("codex").Contains(hidden),
                    "restoring the previous config re-enables sharing");
                await Until(() => Read("SELECT count(*) FROM session WHERE role='responder' AND outcome='completed'") == 4);
                File.Delete(resident.Store.SyncConfig);
                await Reloaded();
                using var failure = new StringWriter();
                Check(await SyncService.Now(manual, address, failure, token) == 1, "removing listener closes port");
                using var failed = JsonDocument.Parse(failure.ToString());
                Check(failed.RootElement[0].GetProperty("outcome").GetString() == "failed" &&
                    Read("SELECT count(*) FROM session WHERE role='initiator'") == 2, "no extra scheduled attempts");
                Console.WriteLine("PASS: idle heartbeat, reload, scheduled dial, invalid config, failed rebind and recovery, manual JSON and exit codes");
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
            async Task Reloaded()
            {
                // The first heartbeat may belong to a tick that read the old file.
                for (var i = 0; i < 2; i++)
                {
                    var before = Read("SELECT confirmed_until_at FROM _runs");
                    await Until(() => Read("SELECT confirmed_until_at FROM _runs") > before);
                }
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

        async Task<(Session Pull, Session Offer)> Pair(SyncEngine initiator, SyncConfig? receiver = null)
        {
            var dialing = initiator.Connect(endpoint, receiver ?? fast, token);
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
            Check(pair.Pull.Transfers.Any(t => t.StreamId == databaseId && t.Outcome == "refused" &&
                t.Reason!.Contains(reason, StringComparison.OrdinalIgnoreCase)), "refusal: " + reason);
        }

        async Task<Session> Scripted(Action<Wire> action)
        {
            var dialing = client.Connect(endpoint, fast, token);
            using (var socket = await listener.AcceptTcpClientAsync(token))
            {
                action(Greet(socket));
            }
            return await dialing;
        }

        Wire Greet(TcpClient socket)
        {
            var wire = new Wire(socket, new Session("responder", endpoint));
            wire.Send(Tag.Hello, new Hello(Hello.CurrentProtocol, "dev", "fixture", "test", SegmentContract.Version), SyncJson.Default.Hello);
            _ = wire.Receive(Tag.Hello, SyncJson.Default.Hello);
            for (var i = 0; i < 5; i++)
            {
                var t = wire.Receive(Tag.Clock, SyncJson.Default.Clock);
                wire.Send(Tag.Clock, t, SyncJson.Default.Clock);
            }
            return wire;
        }

        (string Id, string Path) Fixture(Instance instance, StreamSchema schema, bool seal)
        {
            string path, stream;
            using (var writer = new SegmentStreamWriter(instance.Store.Root, schema, "test", clockUtcMs: () => 1000))
            {
                path = writer.CurrentPath;
                stream = writer.StreamId;
                writer.Run(r => r.WriteCoverage("test", "snapshot", 1000, 1000, "complete"));
            }
            File.Delete(instance.Store.SegmentPointerFile(schema.Category, schema.Source));
            Update(path, $"UPDATE _segment SET platform='windows', hardware_uuid='{foreign}', machine_guid=NULL");
            Update(path, "PRAGMA journal_mode=DELETE");
            if (seal) Seal(path);
            return (stream, path);
        }

        static void Seal(string path)
        {
            Update(path, "PRAGMA journal_mode=DELETE; UPDATE _segment SET sealed_at=2000,write_version=write_version+1");
            Store.SetReadOnly(path, true);
        }

        static void Update(string path, string sql)
        {
            using var db = DatabaseSnapshot.Open(path, SqliteOpenMode.ReadWrite);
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
    }
}
