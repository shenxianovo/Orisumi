using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;
using Orisumi.Query;

internal static class SegmentChecks
{
    internal static async Task Run(string[] args)
    {
        if (args is ["--leave-journal", var journalPath])
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = journalPath, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=DELETE; PRAGMA cache_size=4; BEGIN IMMEDIATE;
                UPDATE _segment SET contract_version=1;
                CREATE TABLE unfinished AS SELECT zeroblob(500000) AS value;
                """;
            command.ExecuteNonQuery();
            Environment.Exit(0); // Do not close the connection. Recovery must roll back uncommitted pages.
        }

        var temp = Directory.CreateTempSubdirectory("orisumi-segment-");
        try
        {
            var start = DateTimeOffset.Parse("2026-11-30T23:55:00Z").ToUnixTimeMilliseconds();
            var december = start + 10 * 60_000;
            long now = start;
            FieldSpec[] fields = [new("process", "TEXT", "process identity", Channel: "apps"),
                new("window", "TEXT", "window title", Channel: "windows"),
                new("bytes", "INTEGER", "byte count", Unit: "B", Together: "size"),
                new("total", "INTEGER", "expected bytes", Unit: "B", Together: "size")];
            var focus = new KindSpec("focus", ObservationKind.Continuous, IdentityScope.Device, true, "notify", "object ID", "focus changes", "", fields, HasCleared: true);
            var eventKind = new KindSpec("visit", ObservationKind.Event, IdentityScope.Device, false, "log", "", "visits", "",
                [new("url", "TEXT", "URL", NotNull: true)], MinimalEnvelope: true);
            var schema = new StreamSchema("facts", "browser", [focus, eventKind]);
            foreach (var invalid in new FieldSpec[] { new("requested_at", "TEXT", "", "utc_ms"), new("requested_at", "INTEGER", "") })
            {
                var sampled = focus with { Observation = ObservationKind.Sampled, Fields = [invalid] };
                Throws<ArgumentException>(() => _ = new StreamSchema("facts", "browser", [sampled]).SchemaHash);
            }
            foreach (var changed in new[] { focus with { Observation = ObservationKind.Sampled }, focus with { IdentityScope = IdentityScope.Profile } })
            {
                var root = Path.Combine(temp.FullName, $"semantic-change-{changed.Observation}");
                string first;
                using (var writer = new SegmentStreamWriter(root, schema, "fixture"))
                {
                    first = writer.CurrentPath;
                    writer.Run(r => r.WriteState("focus", "a", "set", start, null, new Dictionary<string, object?> { ["process"] = "p" }));
                }
                using var next = new SegmentStreamWriter(root, schema with { Kinds = [changed] }, "fixture");
                Check((long)Sql(next.CurrentPath, "SELECT count(*) FROM focus")! == 0, "incompatible state must not carry");
                Check(SegmentFolder.FoldLatest([first], "focus")["a"].Values["process"] is "p" &&
                    !SegmentFolder.FoldLatest([first, next.CurrentPath], "focus").ContainsKey("a"),
                    "an identity or observation change ends old state without losing its history");
            }
            {
                var recovery = new Store(Path.Combine(temp.FullName, "hot journal"));
                string current;
                using (var writer = new SegmentStreamWriter(recovery.Root, schema, "fixture")) current = writer.CurrentPath;
                Check(await RunProcess.Run(RunProcess.Dotnet, [typeof(SegmentChecks).Assembly.Location, "Segment", "--leave-journal", current],
                    TextWriter.Null, default) == 0 && File.Exists(current + "-journal"), "fixture left a rollback journal");
                SegmentContract.RequireCurrent(recovery);
                Check((long)Sql(current, "SELECT contract_version FROM _segment")! == SegmentContract.Version &&
                    !File.Exists(current + "-journal"), "preflight recovers a hot rollback journal before reading the contract");
            }
            {
                var otherStore = new Store(Path.Combine(temp.FullName, "other-contract"));
                string segment;
                using (var writer = new SegmentStreamWriter(otherStore.Root, schema, "fixture")) segment = writer.CurrentPath;
                var currentPointer = otherStore.SegmentPointerFile("facts", "browser");
                var other = otherStore.SegmentFile("facts", "browser", new string('e', 32), SegmentFileName.Parse(Path.GetFileName(segment))!.Value);
                Directory.CreateDirectory(Path.GetDirectoryName(other)!);
                File.Copy(segment, other);
                Sql(other, "UPDATE _segment SET contract_version=2", write: true);
                RejectOldStore();
                File.Delete(other);
                Sql(segment, $"UPDATE _segment SET contract_version={SegmentContract.Version - 1}", write: true);
                var report = SegmentChecker.Check(segment);
                Check(!report.Valid && report.Errors.Any(e => e.Contains("contract_version")), "old contract reported by check");
                await Cli(segment, true, 1);
                Throws<MigrationRequiredException>(() => ActivityQuery.Read(otherStore, new(TimeZoneInfo.Utc, start, december)).ToArray());
                RejectOldStore();
                File.Delete(currentPointer);
                RejectOldStore();
                Check(!File.Exists(currentPointer), "an old export without pointers cannot start a new stream");
                Check((long)Sql(segment, "SELECT count(*) FROM _runs")! == 1, "an old contract cannot start another run");

                void RejectOldStore()
                {
                    try { using var unexpected = new SegmentStreamWriter(otherStore.Root, schema, "fixture"); }
                    catch (MigrationRequiredException e) when (e.Message.Contains("迁移")) { return; }
                    throw new Exception("unmigrated store accepted");
                }
            }
            {
                var statements = new Store(Path.Combine(temp.FullName, "old-statements"));
                string segment;
                using (var writer = new SegmentStreamWriter(statements.Root, StatementsSchema.Schema, "fixture")) segment = writer.CurrentPath;
                Sql(segment, $"UPDATE _segment SET contract_version={SegmentContract.Version - 1}", write: true);
                Throws<MigrationRequiredException>(() => Rules.Latest(statements));
            }
            foreach (var (current, change) in new[]
            {
                (StatementsSchema.Schema, "UPDATE _kinds SET observation='continuous'"),
                (StatementsSchema.Schema, "UPDATE _kinds SET identity_scope='device'"),
                (StatementsSchema.Schema, "DELETE FROM _fields WHERE name='version'"),
                (XSchema.Schema, "UPDATE _fields SET name='started_at' WHERE kind='engagement' AND name='requested_at'"),
                (BilibiliSchema.Schema, "UPDATE _fields SET name='following' WHERE kind='follow' AND name='present'"),
                (AntigravitySchema.Schema, "UPDATE _fields SET description='旧输入' WHERE kind='step' AND name='input_tokens'")
            })
            {
                var unmigrated = new Store(temp.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName);
                string segment;
                using (var writer = new SegmentStreamWriter(unmigrated.Root, current, "fixture")) segment = writer.CurrentPath;
                Sql(segment, change, write: true);
                Reject(() =>
                {
                    if (current.Category == "statements") Rules.Latest(unmigrated);
                    else _ = FactStream.Read(unmigrated, current.Source).ToArray();
                });
                Reject(() => { using var writer = new SegmentStreamWriter(unmigrated.Root, current, "fixture"); });
                var report = SegmentChecker.Check(segment);
                Check(!report.Valid && report.Errors.Any(e => e.Contains("orisumi-dev dev migrate-v8 --help")),
                    $"expected the migration help command for {change}, got {string.Join(", ", report.Errors)}");

                void Reject(Action run)
                {
                    try { run(); }
                    catch (MigrationRequiredException e) when (e.Message.Contains("migrate-v8")) { return; }
                    throw new Exception($"accepted old declaration: {change}");
                }
            }
            {
                var physical = new Store(Path.Combine(temp.FullName, "physical"));
                string segment;
                using (var writer = new SegmentStreamWriter(physical.Root, schema, "fixture")) segment = writer.CurrentPath;
                Sql(segment, """
                    PRAGMA writable_schema=ON;
                    UPDATE sqlite_schema SET sql=replace(sql, quote('event'), quote('event') || ',' || quote('attr'))
                    WHERE name='_kinds';
                    PRAGMA writable_schema=OFF;
                    """, write: true);
                var report = SegmentChecker.Check(segment);
                Check(!report.Valid && report.Errors.Any(e => e.Contains("_kinds")), "old shape constraint with current metadata");
            }
            Check(schema.SchemaHash != (schema with { Kinds = [focus with { KeyMeaning = "session ID" }, eventKind] }).SchemaHash,
                "key semantics change the schema even if SQL types stay the same");
            {
                var phone = new Store(Path.Combine(temp.FullName, "resumable"));
                SegmentStreamWriter Resume(long at, string identity = "1") => new(phone.Root, schema, identity, clockUtcMs: () => at, resumable: true);
                long first;
                using (var writer = Resume(start))
                {
                    first = writer.RunId;
                    writer.Run(r => r.WriteState("focus", "front", "set", start, null, V(("window", "A"))), observedThrough: start + 1);
                    Throws<IOException>(() => { using var duplicate = Resume(start); });
                }
                string resumed;
                using (var writer = Resume(december))
                {
                    resumed = writer.CurrentPath;
                    Check(writer.Resumed && writer.RunId == first && SegmentFileName.Parse(Path.GetFileName(resumed))!.Value.SegmentNo == 2, "run resumes across a month rollover");
                    writer.Run(r => r.GetState("focus", "front") is { Run: var run } && run == first ? 0 : throw new Exception("lost baseline"), observedThrough: december + 1);
                }
                using (var writer = Resume(december + 2, "2")) Check(!writer.Resumed && writer.RunId == first + 1, "a new identity starts another run");
                Check(Convert.ToInt64(Sql(resumed, $"SELECT stopped_at FROM _runs WHERE run={first}")) == december + 1, "the earlier run ends where it was last confirmed");
                using (var writer = Resume(december + 3, "2")) { writer.Stop(); }
                using (var writer = Resume(december + 4, "2")) Check(!writer.Resumed && writer.RunId == first + 2, "a stopped run is not resumed");
                Check(SegmentChecker.Check(resumed).Valid, "resumed run contract");
            }
            Check(schema.SchemaHash != (schema with { Kinds = [focus with { Observation = ObservationKind.Sampled }, eventKind] }).SchemaHash &&
                schema.SchemaHash != (schema with { Kinds = [focus with { IdentityScope = IdentityScope.Account }, eventKind] }).SchemaHash,
                "observation and identity scope are part of the schema hash");
            CarryFields(temp.FullName, start);
            Confirmations(Path.Combine(temp.FullName, "confirm"), 1000, december);
            var store = new Store(Path.Combine(temp.FullName, "store"));
            var pointer = store.SegmentPointerFile(schema.Category, schema.Source);
            Check(Path.GetFileName(pointer) == "facts.browser.json", "pointer names follow category and source");
            string old, hot, oldPointer;
            Check(SegmentFileName.Parse("000001-2026-11.r1.sqlite")?.SegmentNo == 1, "canonical name");
            foreach (var bad in new[] { "000000-2026-11.r1.sqlite", "000001-0000-11.r1.sqlite", "000001-2026-13.r1.sqlite",
                "000001-2026-11.r0.sqlite", "000001-2026-11.r01.sqlite", "000001-2026-11.r1.sqlite.init" })
                Check(SegmentFileName.Parse(bad) == null, bad);
            using (var writer = Writer())
            {
                old = writer.CurrentPath;
                oldPointer = File.ReadAllText(pointer);
                Throws<IOException>(() => { using var duplicate = Writer(); });
                writer.Run(r =>
                {
                    r.WriteChannel(start, "apps", 1);
                    r.WriteChannel(start, "windows", 1);
                    r.WriteState("focus", "front", "set", start, "notify", V(("process", "app"), ("window", "A"), ("bytes", 1), ("total", 2)));
                    r.WriteState("focus", "front", "set", start + 1, "notify", V(("window", "")));
                    r.WriteState("focus", "front", "set", start + 2, "notify", V(("process", null)), ["window"]);
                    r.WriteChannel(start + 3, "apps", 0, "notify", "denied");
                    r.WriteState("focus", "front", "set", start + 4, "notify", clearedFields: ["bytes", "total"]);
                    r.WriteState("focus", "front", "set", start + 5, "notify", V(("window", "back")));
                    r.WriteChannel(start + 6, "apps", 1);
                    r.WriteState("focus", "finished", "set", start, "notify", V(("window", "closed")));
                    string[] scopes = ["cursor", "cursor:1", "cursor:2", "cursora", "test\uFFFF", "test\uFFFF/a", "test🗂/a", "test\U0010FFFF/a"];
                    foreach (var scope in scopes) r.SetProgress(scope, "17");
                    foreach (var prefix in new[] { "", "cursor:", "test\uFFFF", "test🗂", "test\U0010FFFF", "missing:" })
                        Check(r.GetProgressByPrefix(prefix).Keys.ToHashSet().SetEquals(scopes.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))),
                            "Progress prefix selection: " + prefix);
                    return r.WriteEvent("visit", start + 9, V(("url", "example")), eventAtUtcMs: start - 100);
                }, observedThrough: start + 10);

                var ctx = SegmentFolder.LoadStreamContext([old], start, start + 10);
                var window = Spans([old], "window", start, start + 10);
                Check(window.Select(s => (s.Start - start, s.End - start, s.Value)).SequenceEqual([
                    (0L,1L,"A"), (1L,2L,""), (2L,5L,"?"), (5L,10L,"back")]), "empty, unknown and omitted fields");
                var apps = Spans([old], "process", start, start + 10);
                Check(apps.Select(s => (s.Start - start, s.End - start, s.Value)).SequenceEqual([(0L, 3L, "app")]), "channel outage ends span without resurrecting stale value");
                var sizes = SegmentFolder.FoldField<long?>([old], ctx, "focus", "bytes", start, start + 10, (r, i) => r.GetInt64(i), -1, "front");
                Check(sizes is [{ Value: 1, End: var clearAt }, { Value: null, Start: var emptyAt }] && clearAt == start + 4 && emptyAt == clearAt,
                    "numeric clear starts a known empty span");
                var last = SegmentFolder.FoldLatest([old], "focus")["front"];
                Check(last.Values.ContainsKey("bytes") && last.Values["bytes"] == null, "numeric clear survives folding");
                Check(Convert.ToInt64(Sql(old, "SELECT event_time_min FROM _segment")) == start - 100, "source event time envelope");
                Throws<ArgumentException>(() => writer.Run(r => r.WriteState("focus", "front", "set", start, null, V(("bytes", 3)))));
                Throws<ArgumentException>(() => writer.Run(r => r.WriteState("focus", "front", "set", start, null, V(("window", "x")), ["window"])));
                Throws<ArgumentException>(() => writer.Run(r => r.WriteState("focus", "front", "set", start, null, unknownFields: ["undeclared"])));
                Throws<ArgumentException>(() => writer.Run(r => r.WriteState("focus", "front", "set", start, null, clearedFields: ["window"])));
                Throws<IOException>(() => writer.Run<int>(r =>
                {
                    r.WriteState("focus", "front", "gone", start, null);
                    r.SetProgress("cursor", "99");
                    throw new IOException("source failed");
                }, failureScope: "windows"));
                Check((long)Sql(old, "SELECT count(*) FROM _coverage WHERE scope='windows' AND evidence='read_failed'")! == 1, "rollback diagnostic");
                using var peer = Writer("profile2");
                peer.Run(r => r.WriteState("focus", "peer", "set", start, null, V(("window", "second profile"))));
                now = december;
                writer.Run(r => { Check(r.GetProgress("cursor") == "17", "progress and rollback"); return r.WriteEvent("visit", now, V(("url", "next"))); });
                hot = writer.CurrentPath;
                Check(hot != old && Path.GetFileName(hot) == "000002-2026-12.r1.sqlite", "month rollover");
                Check(File.GetAttributes(old).HasFlag(FileAttributes.ReadOnly) && (string?)Sql(old, "PRAGMA journal_mode") == "delete", "standalone sealed segment");
                if (OperatingSystem.IsMacOS()) Check(File.GetUnixFileMode(old) == UnixFileMode.UserRead &&
                    File.GetUnixFileMode(hot) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "0400/0600");
                Check((long)Sql(hot, "SELECT seq_min FROM _segment")! == (long)Sql(old, "SELECT seq_max FROM _segment")! + 1, "global sequence after rollover");
                Check((long)Sql(hot, "SELECT count(DISTINCT key) FROM focus WHERE op='carry' AND key IN ('peer','front')")! == 2 &&
                    (long)Sql(hot, "SELECT at FROM focus WHERE op='carry' AND key='front' AND cleared='bytes,total'")! == start + 4 &&
                    (long)Sql(hot, "SELECT at FROM focus WHERE op='carry' AND key='front' AND window='back'")! == start + 5 &&
                    (long)Sql(hot, "SELECT count(*) FROM focus WHERE key='finished'")! == 0, "peer, filtered carries and per-field timestamps");
                Check((long)Sql(hot, "SELECT count(*) FROM _runs WHERE stopped_at IS NULL")! == 2 &&
                    (long)Sql(hot, "SELECT count(DISTINCT name) FROM channel")! == 2 &&
                    (long)Sql(hot, "SELECT available FROM channel WHERE name='apps' AND available IS NOT NULL")! == 1 &&
                    (string?)Sql(hot, "SELECT mode FROM channel WHERE name='apps' AND mode IS NOT NULL") == "notify",
                    "active runs and latest channels preserve both available and mode");
                var coldLatest = SegmentFolder.FoldLatest([hot], "focus")["front"];
                var stitchLatest = SegmentFolder.FoldLatest([old, hot], "focus")["front"];
                Check(!coldLatest.Values.ContainsKey("process") && !stitchLatest.Values.ContainsKey("process") &&
                    Equals(coldLatest.Values["window"], "back") && Equals(stitchLatest.Values["window"], "back"),
                    "FoldLatest matches cold and stitched reads after channel outage");
                now += 20;
                writer.Run(r => r.WriteState("focus", "front", "gone", december + 10, null));
                peer.Run(r => r.WriteEvent("visit", now, V(("url", "peer"))));
                Check(peer.CurrentPath == hot, "existing writer follows rollover");
                var filtered = SegmentFolder.FoldField([old, hot], SegmentFolder.LoadStreamContext([old, hot], december, now),
                    "focus", "window", december, now, (r, i) => r.GetString(i), "?", "finished");
                Check(filtered.Count == 0, "filtered state ends at the last confirmed predecessor interval");
                var complete = FactStream.Read(store, "browser").Single().ContiguousGroups().Single();
                Check(complete.Paths.SequenceEqual([old, hot]) && complete.EffectiveAt(start) == start,
                    "an intact stream has no gap boundary");
                var tail = SegmentFolder.ContiguousGroups([hot]).Single();
                StreamCoverage[] reads = [
                    new(1, 1, "usage", "replay", start, start + 1, "complete", null),
                    new(2, 1, "usage", "replay", start + 4, december, "complete", null),
                    new(3, 1, "usage", "replay", start + 2, start + 4, "complete", null),
                    new(4, 1, "usage", "replay", start, december, "retention_uncertain", null),
                    new(5, 2, "usage", "replay", start, december, "complete", null),
                    new(6, 1, "other", "replay", start, december, "complete", null)];
                Check(tail.GapEnd == december && tail.EffectiveAt(start) == december &&
                    tail.EffectiveAt(now) == now && tail.ReplayStart(start, 1, "usage", reads) == start + 2,
                    "only connected complete replay for this run and scope can restore an earlier boundary");
                Check(tail.ReplayStart(start, 1, "usage", [new(7, 1, "usage", "replay", start - 10, start, "complete", null)]) == start - 10,
                    "Android can timestamp a complete replay through channel opening before segment creation");
                var cold = Spans([hot], "window", start, now);
                Check(cold.Single().Start == december && cold.Single().ObservedAt == start + 5,
                    "a missing prefix bounds carry at segment creation and retains the original observation");
                var stitched = Spans([old, hot], "window", december, now);
                Check(stitched.SequenceEqual(Spans([hot, old], "window", december, now)) &&
                    cold is [{ Value: "back", End: var end }] && end == december + 10 && cold[0].At == december &&
                    cold[0].Seq == (long)Sql(hot, "SELECT seq FROM focus WHERE op='carry' AND window='back'")! &&
                    stitched.Single() == (cold[0] with { Seq = window[^1].Seq, At = start + 5 }), "same span, carry versus original provenance");
                Check(Spans([hot], "process", december, now).Count == 0 && Spans([old, hot], "process", december, now).Count == 0,
                    "invalidated pre-outage field is not resurrected after rollover");
            }
            Valid(old); Valid(hot);
            Check(!File.Exists(hot + "-wal") && !File.Exists(hot + "-shm"), "checking checkpointed unsealed WAL creates no sidecars");
            Check(store.FactSources().SequenceEqual(["browser"]) && store.FactStreams("browser").Count() == 1, "read-only discovery");
            await Cli(hot, false, 0);
            await Cli(hot, true, 0);
            Check(!File.Exists(hot + "-wal") && !File.Exists(hot + "-shm"), "CLI check creates no sidecars on checkpointed unsealed WAL");
            var missing = Path.Combine(temp.FullName, "missing.sqlite");
            await Cli(missing, true, 1);
            File.WriteAllText(missing, "wrong format");
            await Cli(missing, true, 1);

            Damage("ALTER TABLE focus ADD COLUMN extra TEXT", "column");
            Damage("UPDATE _kinds SET identity_scope='global'", "schema_hash");
            Damage("UPDATE _kinds SET observation='sampled' WHERE shape='event'", "Invalid kind");
            Damage("UPDATE _segment SET schema_hash='invalid'", "schema_hash");
            Damage("UPDATE focus SET unknown='bogus' WHERE seq=(SELECT min(seq) FROM focus)", "unknown");
            Damage("UPDATE focus SET unknown='window' WHERE window='A'", "unknown");
            Damage("UPDATE focus SET total=NULL WHERE bytes=1", "together");
            Damage("UPDATE focus SET cleared='window' WHERE unknown='window'", "cleared");
            Damage("UPDATE focus SET window=NULL, cleared='window' WHERE window='A'", "cleared");
            Damage("UPDATE channel SET seq=(SELECT min(seq) FROM focus) WHERE seq=(SELECT min(seq) FROM channel)", "duplicate seq");
            Damage("PRAGMA journal_mode=WAL", "journal_mode");
            Damage("UPDATE _segment SET seq_max=900", "seq_max mismatch");
            Damage("UPDATE _segment SET event_time_min=event_time_max+1", "event_time bounds");
            Damage("UPDATE _segment SET observed_time_min=observed_time_max+1", "observed_time bounds");
            Damage("""
                PRAGMA foreign_keys=OFF;
                CREATE TABLE channel_no_fk (seq INTEGER PRIMARY KEY, run INTEGER NOT NULL, at INTEGER NOT NULL, name TEXT NOT NULL, available INTEGER CHECK(available IN (0,1)), mode TEXT, reason TEXT);
                INSERT INTO channel_no_fk SELECT * FROM channel;
                DROP TABLE channel;
                ALTER TABLE channel_no_fk RENAME TO channel;
                INSERT INTO channel VALUES(999, 999, 0, 'apps', 1, NULL, NULL);
                """, "foreign key");
            Damage("""
                PRAGMA foreign_keys=OFF;
                CREATE TABLE channel_no_check (seq INTEGER PRIMARY KEY, run INTEGER NOT NULL REFERENCES _runs(run), at INTEGER NOT NULL, name TEXT NOT NULL, available INTEGER, mode TEXT, reason TEXT);
                INSERT INTO channel_no_check SELECT * FROM channel;
                DROP TABLE channel;
                ALTER TABLE channel_no_check RENAME TO channel;
                UPDATE channel SET available=2 WHERE seq=(SELECT min(seq) FROM channel);
                """, "channel.available");
            Damage("UPDATE _coverage SET start_at=10, end_at=30; UPDATE _segment SET event_time_min=10, event_time_max=10;", "event_time");
            // Deleting one together member from a carry row must also fail validation.
            {
                var carryCopy = Path.Combine(temp.FullName, Guid.NewGuid() + ".sqlite");
                File.Copy(hot, carryCopy);
                Sql(carryCopy, "UPDATE focus SET cleared='bytes' WHERE op='carry' AND key='front' AND cleared IS NOT NULL", true);
                var errors = SegmentChecker.Check(carryCopy).Errors;
                Check(errors.Any(e => e.Contains("together", StringComparison.OrdinalIgnoreCase)), $"carry together: {string.Join(", ", errors)}");
            }
            void Damage(string update, string expected)
            {
                var copy = Path.Combine(temp.FullName, Guid.NewGuid() + ".sqlite");
                File.Copy(old, copy);
                Store.SetReadOnly(copy, false);
                Sql(copy, update, true);
                var errors = SegmentChecker.Check(copy).Errors;
                Check(errors.Any(e => e.Contains(expected, StringComparison.OrdinalIgnoreCase)), $"{update}: {string.Join(", ", errors)}");
                Check(!File.Exists(copy + "-wal"), "checking creates no WAL for sealed files");
            }

            // Model both durable crash points on disk, with the pointer still naming the sealed predecessor.
            var hotCarryCount = (long)Sql(hot, "SELECT count(*) FROM focus WHERE op='carry'")!;
            File.WriteAllText(pointer, oldPointer);
            var sealedDigest = SegmentReplacement.Digest(old);
            Store.SetReadOnly(old, false);
            using (var recovered = Writer())
            {
                Check(new FileInfo(old).IsReadOnly && SegmentReplacement.Digest(old) == sealedDigest,
                    "restoring the read-only bit must preserve the sealed revision's digest");
                Check(recovered.CurrentPath == hot && recovered.Run(r => r.GetProgress("cursor")) == "17", "published successor recovery");
                Check((long)Sql(hot, "SELECT count(*) FROM focus WHERE op='carry'")! == hotCarryCount, "recovery never repeats carry");
            }

            var stageStore = new Store(Path.Combine(temp.FullName, "stage"));
            now = start;
            string stagingPath, firstPointer;
            using (var stage = new SegmentStreamWriter(stageStore.Root, schema, "one", clockUtcMs: () => now))
            {
                firstPointer = File.ReadAllText(stageStore.SegmentPointerFile("facts", "browser"));
                stage.Run(r => { r.SetProgress("source", "23"); return r.WriteState("focus", "x", "set", now, null, V(("window", "X"))); });
                now = december;
                stage.Run(r => 0);
                stagingPath = stage.CurrentPath;
            }
            File.Move(stagingPath, stagingPath + ".init");
            File.WriteAllText(stageStore.SegmentPointerFile("facts", "browser"), firstPointer);
            using (var stage = new SegmentStreamWriter(stageStore.Root, schema, "two", clockUtcMs: () => now, shouldCarry: (_, _, _) => false))
            {
                Check(stage.CurrentPath == stagingPath && stage.Run(r => r.GetProgress("source")) == "23", "staged successor recovery");
                Check((long)Sql(stagingPath, "SELECT count(*) FROM focus WHERE op='carry'")! == 1, "single staged carry");
                Valid(stagingPath);
            }

            var revisedFocus = focus with { Fields = [.. fields, new("workspace", "TEXT", "workspace name")] };
            var revised = new StreamSchema("facts", "browser", [revisedFocus, eventKind]);
            Check(revised.SchemaHash != schema.SchemaHash && new StreamSchema("facts", "browser", [eventKind, focus]).SchemaHash == schema.SchemaHash,
                "schema hash changes with fields and ignores kind declaration order");
            now++;
            using (var next = new SegmentStreamWriter(store.Root, revised, "upgrade", clockUtcMs: () => now))
            {
                Check(Path.GetFileName(next.CurrentPath).StartsWith("000003-"), "schema rollover at open");
                next.Run(r => r.WriteState("focus", "front", "set", now, null, V(("workspace", "desktop"))), observedThrough: now + 2);
                var paths = new[] { old, hot, next.CurrentPath };
                Check(Spans(paths, "workspace", now, now + 2) is [{ Value: "desktop" }], "reading new field across old schemas");
                Valid(next.CurrentPath);
            }
            var cap = new Store(Path.Combine(temp.FullName, "capped"));
            using (var sized = new SegmentStreamWriter(cap.Root, schema, "limited", maxSegmentBytes: 100_000))
            {
                var before = sized.CurrentPath;
                sized.Run(r => r.WriteEvent("visit", now, V(("url", new string('a', 110_000)))));
                sized.Run(r => r.WriteEvent("visit", now, V(("url", "small"))));
                Check(sized.CurrentPath != before && (long)Sql(sized.CurrentPath, "SELECT seq_min FROM _segment")! == 2, "size rollover");
            }

            // An external writer may leave optional bounds NULL. Allocation still uses all persisted seq columns.
            var external = new Store(Path.Combine(temp.FullName, "external"));
            string externalPath;
            using (var original = new SegmentStreamWriter(external.Root, schema, "one"))
            {
                externalPath = original.CurrentPath;
                original.Run(r => r.WriteEvent("visit", now, V(("url", "first"))));
            }
            Sql(externalPath, "UPDATE _segment SET seq_min=NULL,seq_max=NULL", true);
            using (var reopened = new SegmentStreamWriter(external.Root, schema, "two"))
                Check(reopened.Run(r => r.WriteChannel(now, "apps", 1)) == 2, "initialize seq from every payload table");
            Valid(externalPath);
            var snapshots = new Store(Path.Combine(temp.FullName, "snapshots"));
            using (var snap = new SegmentStreamWriter(snapshots.Root, schema, "snap", clockUtcMs: () => now))
            {
                var objects = Enumerable.Range(0, 10).ToDictionary(i => i.ToString(), i => (IReadOnlyDictionary<string, object?>)V(("process", "app"), ("window", i.ToString())));
                void Snapshot() => snap.Run(r => { r.ReconcileSnapshot("focus", "tabs", ++now, objects); return 0; });
                Snapshot(); Snapshot();
                objects.Remove("3"); objects["4"] = V(("process", "app"), ("window", "edit"));
                Snapshot();
                var path = snap.CurrentPath;
                Check((long)Sql(path, "SELECT count(*) FROM focus")! == 12 &&
                    (long)Sql(path, "SELECT count(DISTINCT obs) FROM focus")! == 2 &&
                    (long)Sql(path, "SELECT count(*) FROM focus WHERE process IS NULL AND window='edit'")! == 1 &&
                    (long)Sql(path, "SELECT count(*) FROM focus WHERE op='gone'")! == 1 &&
                    (long)Sql(path, "SELECT count(*) FROM _coverage WHERE mode='snapshot' AND evidence='complete'")! == 3, "snapshot diff-only");
                snap.Stop(new IOException("stop"));
                Check((string?)Sql(path, "SELECT stop_reason FROM _runs") == "failed", "failed run");
            }
            string[] LatestPaths() => store.LatestSegments(schema.Category, schema.Source, store.FactStreams(schema.Source).Single()).Select(s => s.Path).ToArray();
            var range = SegmentFolder.SelectSegments(LatestPaths(), start - 101, start - 99);
            Check(range.SequenceEqual([old]), "event time pruning");
            var revision = old.Replace(".r1.", ".r2.");
            File.Copy(old, revision); Store.SetReadOnly(revision, false);
            Sql(revision, "UPDATE _segment SET revision=2", true);
            Check(SegmentFolder.SelectSegments(LatestPaths(), start - 101, start - 99).SequenceEqual([revision]), "highest revision");
            File.WriteAllText(pointer, "{}");
            Throws<InvalidDataException>(() => { using var corrupt = Writer(); });

            // Regression coverage for review findings: clock rollback, carry channels/stopped runs, scoped/cross-run/four-state
            // snapshots, BLOB cloning, REAL float/double equality, seq_max=NULL reuse, r2 recovery, long-reader seal deferral,
            // channel schema evolution, and oversized carry rollover loop guard.
            {
                // 1. Clock rollback on channel and field updates (P1 #2, P2 #10)
                var rollbackStore = new Store(Path.Combine(temp.FullName, "rollback"));
                var t0 = start;
                using (var rw = new SegmentStreamWriter(rollbackStore.Root, schema, "rb", clockUtcMs: () => t0))
                {
                    rw.Run(r =>
                    {
                        r.WriteChannel(t0 + 30, "apps", 0, reason: "lost");
                        r.WriteChannel(t0 + 20, "apps", 1);
                        r.WriteState("focus", "k", "set", t0 + 31, null, V(("process", "recovered")));
                        r.WriteState("focus", "k", "set", t0 + 10, null, V(("window", "A")));
                        r.WriteState("focus", "k", "set", t0 + 30, null, V(("window", "B")));
                        r.WriteState("focus", "k", "set", t0 + 20, null, V(("window", "C")));
                        return 0;
                    }, observedThrough: t0 + 50);
                    var p = rw.CurrentPath;
                    var c = SegmentFolder.LoadStreamContext([p], t0, t0 + 50);
                    var procSpans = SegmentFolder.FoldField([p], c, "focus", "process", t0, t0 + 50, (r, i) => r.GetString(i), "?", "k");
                    Check(procSpans.Select(s => (s.Start - t0, s.End - t0, s.Value)).SequenceEqual([(31L, 50L, "recovered")]),
                        "clock rollback on channel follows seq order");
                    var winSpans = SegmentFolder.FoldField([p], c, "focus", "window", t0, t0 + 50, (r, i) => r.GetString(i), "?", "k");
                    Check(winSpans.Select(s => (s.Start - t0, s.End - t0, s.Value)).SequenceEqual([(10L, 20L, "A"), (20L, 50L, "C")]),
                        "clock rollback on field updates produces non-overlapping spans");
                    Valid(p);
                }

                // 2. Carry preserves split available/mode rows and stopped-run channel evidence (P1 #3)
                var chStore = new Store(Path.Combine(temp.FullName, "carry-channel"));
                var chNow = start;
                string chSeg1, chSeg2;
                using (var w1 = new SegmentStreamWriter(chStore.Root, schema, "c1", clockUtcMs: () => chNow))
                {
                    chSeg1 = w1.CurrentPath;
                    w1.Run(r =>
                    {
                        r.WriteChannel(chNow, "apps", 1, "notify");
                        r.WriteState("focus", "s1", "set", chNow, null, V(("process", "P"), ("window", "W")));
                        r.WriteChannel(chNow + 3, "apps", 0, reason: "denied");
                        r.WriteChannel(chNow + 4, "apps", mode: "poll");
                        return 0;
                    }, observedThrough: chNow + 10);
                    w1.Stop();
                }
                chNow = december;
                using (var w2 = new SegmentStreamWriter(chStore.Root, schema, "c2", clockUtcMs: () => chNow))
                {
                    chSeg2 = w2.CurrentPath;
                    w2.Run(r => 0, observedThrough: chNow + 10);
                }
                var chCtx2 = SegmentFolder.LoadStreamContext([chSeg2], start, december + 10);
                var chCtxBoth = SegmentFolder.LoadStreamContext([chSeg1, chSeg2], start, december + 10);
                Check(chCtx2.Channels.Any(c => c.Name == "apps" && c.Available == 0 && c.Reason == "denied") &&
                    chCtx2.Channels.Any(c => c.Name == "apps" && c.Mode == "poll"),
                    "carry preserves both available and mode when written on separate rows for carried stopped run");
                Check(chCtxBoth.Channels.Count(c => c.Name == "apps" && c.Available == 0) == 1 &&
                    chCtxBoth.Channels.Count(c => c.Name == "apps" && c.Mode == "poll") == 1,
                    "stitched channel context deduplicates carried available and mode rows");
                Valid(chSeg1); Valid(chSeg2);

                // 3. Multi-profile scoped ReconcileSnapshot, cross-run baseline & provenance, SnapshotState unknown/cleared,
                //    BLOB cloning, REAL float/double equality (P1 #4, #5, #6, #8, P2 #19)
                var extraKind = new KindSpec("item", ObservationKind.Continuous, IdentityScope.Device, true, "snapshot", "id", "extra", "",
                    [new("label", "TEXT", "label", Channel: "lbl"),
                     new("count", "INTEGER", "count", Together: "pair"),
                     new("cap", "INTEGER", "cap", Together: "pair"),
                     new("ratio", "REAL", "ratio"),
                     new("raw", "BLOB", "raw bytes")], HasCleared: true);
                var extraSchema = new StreamSchema("facts", "browser", [extraKind]);
                var snapStore = new Store(Path.Combine(temp.FullName, "snap-advanced"));
                var sNow = start;
                var buf = new byte[] { 1, 2, 3 };
                string snapSeg1, snapSeg2;
                using (var pA = new SegmentStreamWriter(snapStore.Root, extraSchema, "a", "profileA", clockUtcMs: () => sNow))
                using (var pB = new SegmentStreamWriter(snapStore.Root, extraSchema, "b", "profileB", clockUtcMs: () => sNow))
                {
                    snapSeg1 = pA.CurrentPath;
                    pA.Run(r =>
                    {
                        r.WriteChannel(sNow, "lbl", 1);
                        r.ReconcileSnapshot("item", "pA", sNow, new Dictionary<string, SnapshotState>
                        {
                            ["a/1"] = new(V(("label", "A1"), ("count", 7), ("cap", 10), ("ratio", 0.5f), ("raw", buf)))
                        }, keyInScope: k => k.StartsWith("a/", StringComparison.Ordinal));
                        return 0;
                    }, observedThrough: sNow + 20);
                    // Mutating caller's BLOB buffer after commit must not alter cached baseline.
                    buf[0] = 99;
                    pB.Run(r =>
                    {
                        r.ReconcileSnapshot("item", "pB", sNow + 1, new Dictionary<string, SnapshotState>
                        {
                            ["b/1"] = new(V(("label", "B1")))
                        }, keyInScope: k => k.StartsWith("b/", StringComparison.Ordinal));
                        Throws<ArgumentException>(() => r.ReconcileSnapshot("item", "pB", sNow + 2, new Dictionary<string, SnapshotState>
                        {
                            ["a/1"] = new(V(("label", "bad")))
                        }, keyInScope: k => k.StartsWith("b/", StringComparison.Ordinal)));
                        return 0;
                    }, observedThrough: sNow + 20);
                    Check(SegmentFolder.FoldLatest([snapSeg1], "item").ContainsKey("a/1"), "peer scoped snapshot preserves other profile keys");
                    // Snapshot unknown + cleared inside a together group, plus float equality after replay.
                    pA.Run(r =>
                    {
                        r.ReconcileSnapshot("item", "pA", sNow + 3, new Dictionary<string, SnapshotState>
                        {
                            ["a/1"] = new(V(("count", 8), ("ratio", 0.5f)), Unknown: ["label"], Cleared: ["cap"])
                        }, keyInScope: k => k.StartsWith("a/", StringComparison.Ordinal));
                        return 0;
                    }, observedThrough: sNow + 20);
                    // Channel outage -> recovery -> snapshot with same value must re-emit initial value in this run.
                    pA.Run(r =>
                    {
                        r.ReconcileSnapshot("item", "pA", sNow + 4, new Dictionary<string, SnapshotState>
                        {
                            ["a/1"] = new(V(("label", "ok"), ("count", 8), ("ratio", 0.5f)), Cleared: ["cap"])
                        }, keyInScope: k => k.StartsWith("a/", StringComparison.Ordinal));
                        r.WriteChannel(sNow + 5, "lbl", 0);
                        r.WriteChannel(sNow + 6, "lbl", 1);
                        r.ReconcileSnapshot("item", "pA", sNow + 7, new Dictionary<string, SnapshotState>
                        {
                            ["a/1"] = new(V(("label", "ok"), ("count", 8), ("ratio", 0.5f)), Cleared: ["cap"])
                        }, keyInScope: k => k.StartsWith("a/", StringComparison.Ordinal));
                        return 0;
                    }, observedThrough: sNow + 20);
                    var lblSpans = SegmentFolder.FoldField([snapSeg1], SegmentFolder.LoadStreamContext([snapSeg1], sNow, sNow + 20),
                        "item", "label", sNow, sNow + 20, (r, i) => r.GetString(i), "?", "a/1");
                    Check(lblSpans.Any(s => s.Start == sNow + 7 && s.End == sNow + 20 && s.Value == "ok"),
                        "post-recovery snapshot re-emits initial value");
                }
                // New run (run 3): default reuseAcrossRuns=false writes initial observation for run 3; partial patch preserves
                // run 1 provenance on untouched fields (and BLOB carries {1,2,3}, not {99,2,3}) across month rollover.
                sNow += 30;
                using (var pA2 = new SegmentStreamWriter(snapStore.Root, extraSchema, "a2", "profileA", clockUtcMs: () => sNow))
                {
                    var beforeCount = (long)Sql(snapSeg1, "SELECT count(*) FROM item WHERE key='a/1'")!;
                    pA2.Run(r =>
                    {
                        // Replaying SQLite REAL double vs C# float 0.5f with reuseAcrossRuns=true must skip unchanged ratio.
                        r.ReconcileSnapshot("item", "pA", sNow, new Dictionary<string, SnapshotState>
                        {
                            ["a/1"] = new(V(("ratio", 0.5f)))
                        }, keyInScope: k => k.StartsWith("a/", StringComparison.Ordinal), reuseAcrossRuns: true);
                        return 0;
                    }, observedThrough: sNow + 5);
                    Check((long)Sql(snapSeg1, "SELECT count(*) FROM item WHERE key='a/1'")! == beforeCount,
                        "REAL float equals replayed SQLite double under reuseAcrossRuns");

                    pA2.Run(r =>
                    {
                        // Default reuseAcrossRuns=false emits run 3's initial observation for label (leaving raw untouched in run 1).
                        r.ReconcileSnapshot("item", "pA", sNow + 1, new Dictionary<string, SnapshotState>
                        {
                            ["a/1"] = new(V(("label", "ok")))
                        }, keyInScope: k => k.StartsWith("a/", StringComparison.Ordinal));
                        return 0;
                    }, observedThrough: sNow + 10);
                    var r3Ctx = SegmentFolder.LoadStreamContext([snapSeg1], sNow, sNow + 10);
                    var r3Spans = SegmentFolder.FoldField([snapSeg1], r3Ctx, "item", "label", sNow, sNow + 10, (r, i) => r.GetString(i), "?", "a/1");
                    Check(r3Spans.Any(s => s.Run == pA2.RunId && s.Value == "ok"), "new run default snapshot writes initial observation");

                    sNow = december;
                    pA2.Run(r => 0, observedThrough: sNow + 5);
                    snapSeg2 = pA2.CurrentPath;
                    var carriedBytes = (byte[])Sql(snapSeg2, "SELECT raw FROM item WHERE op='carry' AND key='a/1' AND raw IS NOT NULL")!;
                    Check(carriedBytes.SequenceEqual(new byte[] { 1, 2, 3 }), "BLOB baseline cloned before caller buffer mutation");
                    var rawRun = (long)Sql(snapSeg2, "SELECT run FROM item WHERE op='carry' AND key='a/1' AND raw IS NOT NULL")!;
                    var labelRun = (long)Sql(snapSeg2, "SELECT run FROM item WHERE op='carry' AND key='a/1' AND label IS NOT NULL")!;
                    Check(rawRun == 1 && labelRun == pA2.RunId, "carry preserves per-field originating run");
                    Valid(snapSeg1); Valid(snapSeg2);
                }

                // 4. External writer leaving seq_max=NULL on live segment AND sealed predecessor never reuses seq (P1 #7)
                var seqNullStore = new Store(Path.Combine(temp.FullName, "seq-null"));
                var snNow = start;
                string snSeg1, snSeg2;
                using (var sw = new SegmentStreamWriter(seqNullStore.Root, schema, "sn", clockUtcMs: () => snNow))
                {
                    snSeg1 = sw.CurrentPath;
                    Check(sw.Run(r => r.WriteEvent("visit", snNow, V(("url", "1")))) == 1, "seq 1");
                    // Simulate external writer inserting seq=2 and clearing seq_max while sw is still open.
                    Sql(snSeg1, $"INSERT INTO channel(seq,run,at,name,available) VALUES(2,{sw.RunId},{snNow},'apps',1); UPDATE _segment SET seq_min=NULL,seq_max=NULL;", true);
                    Check(sw.Run(r => r.WriteEvent("visit", snNow + 1, V(("url", "3")))) == 3, "refresh scans payload tables when seq_max is NULL");
                    snNow = december;
                    // Carry writes channel at seq=4, so the new visit gets seq=5.
                    Check(sw.Run(r => r.WriteEvent("visit", snNow, V(("url", "5")))) == 5, "seq continues past carried channel");
                    snSeg2 = sw.CurrentPath;
                }
                // Seal seg2 externally while leaving seq_min/seq_max NULL, then reopen to exercise HighWater on sealed NULL bounds.
                Sql(snSeg2, $"PRAGMA journal_mode=DELETE; UPDATE _segment SET sealed_at={snNow + 1}, seq_min=NULL, seq_max=NULL;", true);
                using (var sw2 = new SegmentStreamWriter(seqNullStore.Root, schema, "sn2", clockUtcMs: () => snNow + 2))
                    Check(sw2.Run(r => r.WriteEvent("visit", snNow + 2, V(("url", "6")))) == 6,
                        "HighWater scans payload tables when sealed predecessor seq_max is NULL");

                // 5. Channel dependency changing across schema rollover (P2 #11)
                var chEvolStore = new Store(Path.Combine(temp.FullName, "ch-evol"));
                var eNow = start;
                var sV1 = new StreamSchema("facts", "browser",
                    [new KindSpec("focus", ObservationKind.Continuous, IdentityScope.Device, true, "notify", "k", "v1", "", [new("f", "TEXT", "f", Channel: "")])]);
                var sV2 = new StreamSchema("facts", "browser",
                    [new KindSpec("focus", ObservationKind.Continuous, IdentityScope.Device, true, "notify", "k", "v2", "", [new("f", "TEXT", "f", Channel: "Y")])]);
                string eSeg1, eSeg2;
                using (var ew1 = new SegmentStreamWriter(chEvolStore.Root, sV1, "v1", clockUtcMs: () => eNow))
                {
                    eSeg1 = ew1.CurrentPath;
                    ew1.Run(r =>
                    {
                        r.WriteState("focus", "k", "set", eNow, null, V(("f", "A")));
                        r.WriteChannel(eNow + 5, "Y", 0);
                        return 0;
                    }, observedThrough: eNow + 10);
                }
                eNow += 20;
                using (var ew2 = new SegmentStreamWriter(chEvolStore.Root, sV2, "v2", clockUtcMs: () => eNow))
                {
                    eSeg2 = ew2.CurrentPath;
                    ew2.Run(r => 0, observedThrough: eNow + 10);
                }
                var coldEvol = SegmentFolder.FoldField([eSeg2], SegmentFolder.LoadStreamContext([eSeg2], eNow, eNow + 10),
                    "focus", "f", eNow, eNow + 10, (r, i) => r.GetString(i), "?", "k");
                var stitchEvol = SegmentFolder.FoldField([eSeg1, eSeg2], SegmentFolder.LoadStreamContext([eSeg1, eSeg2], eNow, eNow + 10),
                    "focus", "f", eNow, eNow + 10, (r, i) => r.GetString(i), "?", "k");
                Check(coldEvol.Count == 0 && stitchEvol.Count == 0, "per-segment channel dependency matches cold and stitched reads");

                // 6. Crash recovery with superseded r1 pointer advances to r2 (P2 #12)
                var revStore = new Store(Path.Combine(temp.FullName, "rev-recover"));
                var rNow = start;
                string rev1Path, revPointerJson;
                using (var rw1 = new SegmentStreamWriter(revStore.Root, schema, "r1", clockUtcMs: () => rNow))
                {
                    rev1Path = rw1.CurrentPath;
                    revPointerJson = File.ReadAllText(revStore.SegmentPointerFile("facts", "browser"));
                    rw1.Run(r => { r.SetProgress("cursor", "old"); return r.WriteEvent("visit", rNow, V(("url", "a"))); });
                    rNow = december;
                    rw1.Run(r => 0); // seals rev1Path and creates seg 2
                }
                // Delete seg 2, place sealed r2 of seg 1 with updated _progress, and reset pointer to r1.
                foreach (var seg2 in Directory.EnumerateFiles(Path.GetDirectoryName(rev1Path)!, "000002-*"))
                {
                    Store.SetReadOnly(seg2, false);
                    File.Delete(seg2);
                }
                var rev2Path = rev1Path.Replace(".r1.", ".r2.");
                File.Copy(rev1Path, rev2Path);
                Store.SetReadOnly(rev2Path, false);
                Sql(rev2Path, "UPDATE _segment SET revision=2; UPDATE _progress SET value_json='updated' WHERE scope='cursor'", true);
                Store.SetReadOnly(rev2Path, true);
                File.WriteAllText(revStore.SegmentPointerFile("facts", "browser"), revPointerJson);
                using (var rw2 = new SegmentStreamWriter(revStore.Root, schema, "r2", clockUtcMs: () => rNow))
                {
                    Check(Path.GetFileName(rw2.CurrentPath).StartsWith("000002-") && rw2.Run(r => r.GetProgress("cursor")) == "updated",
                        "crash recovery from sealed r1 advances to r2 before creating successor");
                    Valid(rw2.CurrentPath);
                }

                // 7. Long-running reader holding hot segment defers voluntary rollover cleanly without corrupting sealed_at (P2 #13)
                var lockStore = new Store(Path.Combine(temp.FullName, "lock-seal"));
                var lNow = start;
                using (var lw = new SegmentStreamWriter(lockStore.Root, schema, "lk", clockUtcMs: () => lNow))
                {
                    var seg1 = lw.CurrentPath;
                    lw.Run(r => r.WriteEvent("visit", lNow, V(("url", "before"))));
                    using (var reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = seg1, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
                    {
                        reader.Open();
                        using var rcmd = reader.CreateCommand();
                        rcmd.CommandText = "BEGIN; SELECT count(*) FROM visit";
                        rcmd.ExecuteScalar();
                        lNow = december;
                        // Voluntary month rollover must defer while reader holds read snapshot; capture still succeeds.
                        lw.Run(r => r.WriteEvent("visit", lNow, V(("url", "during-read"))));
                        Check(lw.CurrentPath == seg1, "voluntary rollover defers while reader holds hot segment");
                        Check(Sql(seg1, "SELECT sealed_at FROM _segment") is null or DBNull, "deferred segment remains unsealed");
                    }
                    // Once reader closes, next round seals seg1 and rolls over to seg2 cleanly.
                    lw.Run(r => r.WriteEvent("visit", lNow + 1, V(("url", "after-read"))));
                    Check(lw.CurrentPath != seg1 && Path.GetFileName(lw.CurrentPath) == "000002-2026-12.r1.sqlite",
                        "rollover completes once reader releases hot segment");
                    Valid(seg1); Valid(lw.CurrentPath);
                }

                // 8. Oversized carry baseline >= maxSegmentBytes does not loop rollovers (P2 #14)
                var bigCarryStore = new Store(Path.Combine(temp.FullName, "big-carry"));
                var bcNow = start;
                using (var bcw = new SegmentStreamWriter(bigCarryStore.Root, schema, "bc", maxSegmentBytes: 60_000, clockUtcMs: () => bcNow))
                {
                    bcw.Run(r => r.WriteState("focus", "big", "set", bcNow, null, V(("window", new string('x', 70_000)))));
                    // Triggers rollover to seg 2 whose carry baseline alone exceeds 60_000 bytes.
                    bcw.Run(r => 0);
                    var seg2 = bcw.CurrentPath;
                    Check(Path.GetFileName(seg2).StartsWith("000002-"), "oversized state rolled over once");
                    bcw.Run(r => 0);
                    bcw.Run(r => r.WriteEvent("visit", bcNow + 1, V(("url", "tiny"))));
                    Check(bcw.CurrentPath == seg2, "oversized carry baseline does not thrash rollover on empty or small rounds");
                    Valid(seg2);
                }
                // 9. Round 2 review regressions: Carry=false channel rollover, outage-written field re-emitted on recovery,
                //    multi-writer requiring keyInScope, schema removing channel dependency, empty-field carry, mixed-channel
                //    together rejection, clock-rollback outage masking, split channel dedup, unchanged incomplete together
                //    snapshot rejection, large-long vs double precision, stale .init after r2, external observed_time NULL,
                //    read_failed point-in-time end_at, multi-writer oversized carry, and channel-only size rollover.
                {
                    // Mixed channels inside a together group must be rejected at schema declaration time.
                    var badSchema = new StreamSchema("facts", "browser",
                        [new KindSpec("mixed", ObservationKind.Continuous, IdentityScope.Device, true, "notify", "k", "bad", "",
                            [new("a", "INTEGER", "a", Channel: "X", Together: "g"), new("b", "INTEGER", "b", Channel: "", Together: "g")])]);
                    Throws<ArgumentException>(() => _ = badSchema.SchemaHash);

                    // Carry=false state kind with channel outage must roll over cleanly without KeyNotFoundException.
                    var ncStore = new Store(Path.Combine(temp.FullName, "nocarry-ch"));
                    var ncNow = start;
                    var ncSchema = new StreamSchema("facts", "browser",
                        [new KindSpec("ephemeral", ObservationKind.Continuous, IdentityScope.Device, false, "notify", "k", "nc", "", [new("v", "TEXT", "v", Channel: "X")])]);
                    using (var ncw = new SegmentStreamWriter(ncStore.Root, ncSchema, "nc", clockUtcMs: () => ncNow))
                    {
                        ncw.Run(r => { r.WriteChannel(ncNow, "X", 0); return 0; });
                        ncNow = december;
                        ncw.Run(r => r.WriteChannel(ncNow, "X", 1));
                        Valid(ncw.CurrentPath);
                    }

                    // Writing a field while its channel is available=0 must NOT suppress post-recovery snapshot initial value.
                    var outStore = new Store(Path.Combine(temp.FullName, "outage-write"));
                    var oNow = start;
                    using (var ow = new SegmentStreamWriter(outStore.Root, schema, "ow", clockUtcMs: () => oNow))
                    {
                        ow.Run(r =>
                        {
                            r.WriteChannel(oNow + 3, "apps", 0);
                            r.WriteState("focus", "k", "set", oNow + 4, null, V(("process", "A")));
                            r.WriteChannel(oNow + 6, "apps", 1);
                            r.ReconcileSnapshot("focus", "s", oNow + 7, new Dictionary<string, IReadOnlyDictionary<string, object?>>
                            {
                                ["k"] = V(("process", "A"))
                            });
                            return 0;
                        }, observedThrough: oNow + 10);
                        var oCtx = SegmentFolder.LoadStreamContext([ow.CurrentPath], oNow, oNow + 10);
                        var oSpans = SegmentFolder.FoldField([ow.CurrentPath], oCtx, "focus", "process", oNow, oNow + 10, (r, i) => r.GetString(i), "?", "k");
                        Check(oSpans.Select(s => (s.Start - oNow, s.End - oNow, s.Value)).SequenceEqual([(7L, 10L, "A")]),
                            "post-recovery snapshot re-emits field even if written during outage");
                    }

                    // Multi-writer ReconcileSnapshot without keyInScope must throw; unchanged incomplete together must throw;
                    // 9007199254740993L vs 9007199254740992.0 must NOT alias as equal; empty-field object survives carry.
                    var mwStore = new Store(Path.Combine(temp.FullName, "mw-checks"));
                    var mwNow = start;
                    using (var mwA = new SegmentStreamWriter(mwStore.Root, extraSchema, "a", "pA", clockUtcMs: () => mwNow))
                    {
                        Throws<ArgumentException>(() => mwA.Run(r => { r.ReconcileSnapshot("item", "s", mwNow, new Dictionary<string, SnapshotState>()); return 0; }));
                        mwA.Run(r =>
                        {
                            r.ReconcileSnapshot("item", "s", mwNow, new Dictionary<string, SnapshotState>
                            {
                                ["a/1"] = new(V(("count", 9007199254740993L), ("cap", 10L))),
                                ["a/empty"] = new(V())
                            }, keyInScope: k => k.StartsWith("a/", StringComparison.Ordinal));
                            // Incomplete together group must fail even when the supplied member's value is unchanged.
                            Throws<ArgumentException>(() => r.ReconcileSnapshot("item", "s", mwNow + 1, new Dictionary<string, SnapshotState>
                            {
                                ["a/1"] = new(V(("count", 9007199254740993L)))
                            }, keyInScope: k => k.StartsWith("a/", StringComparison.Ordinal)));
                            // 9007199254740992.0 must NOT alias 9007199254740993L.
                            r.ReconcileSnapshot("item", "s", mwNow + 2, new Dictionary<string, SnapshotState>
                            {
                                ["a/1"] = new(V(("count", 9007199254740992.0), ("cap", 10L))),
                                ["a/empty"] = new(V())
                            }, keyInScope: k => k.StartsWith("a/", StringComparison.Ordinal));
                            return 0;
                        }, observedThrough: mwNow + 10);
                        Check((long)Sql(mwA.CurrentPath, "SELECT count(*) FROM item WHERE key='a/1'")! == 2,
                            "large integer vs rounded double does not suppress change");
                        mwNow = december;
                        mwA.Run(r =>
                        {
                            // Empty-field object was carried into seg 2, so omitting it now emits gone.
                            r.ReconcileSnapshot("item", "s", mwNow, new Dictionary<string, SnapshotState>
                            {
                                ["a/1"] = new(V(("count", 9007199254740992.0), ("cap", 10L)))
                            }, keyInScope: k => k.StartsWith("a/", StringComparison.Ordinal));
                            return 0;
                        }, observedThrough: mwNow + 10);
                        Check((long)Sql(mwA.CurrentPath, "SELECT count(*) FROM item WHERE key='a/empty' AND op='gone'")! == 1,
                            "empty-field object survives carry and detects disappearance");
                        Valid(mwA.CurrentPath);
                    }

                    // Schema removing a field's channel must NOT resurrect a value already invalidated under the old channel.
                    var rmChStore = new Store(Path.Combine(temp.FullName, "rm-ch"));
                    var rcNow = start;
                    using (var rc1 = new SegmentStreamWriter(rmChStore.Root, sV2, "v2", clockUtcMs: () => rcNow))
                    {
                        rc1.Run(r =>
                        {
                            r.WriteChannel(rcNow, "Y", 1);
                            r.WriteState("focus", "k", "set", rcNow, null, V(("f", "dead")));
                            r.WriteChannel(rcNow + 2, "Y", 0);
                            return 0;
                        }, observedThrough: rcNow + 5);
                    }
                    rcNow += 10;
                    using (var rc2 = new SegmentStreamWriter(rmChStore.Root, sV1, "v1", clockUtcMs: () => rcNow))
                    {
                        Check((long)Sql(rc2.CurrentPath, "SELECT count(*) FROM focus WHERE op='carry' AND f IS NOT NULL")! == 0,
                            "removing channel dependency on upgrade does not resurrect old invalidated value");
                        Valid(rc2.CurrentPath);
                    }

                    // Clock rollback after outage must NOT resurrect old A during final outage [25, 35).
                    var rbOutStore = new Store(Path.Combine(temp.FullName, "rb-outage"));
                    var roNow = start;
                    using (var row = new SegmentStreamWriter(rbOutStore.Root, schema, "ro", clockUtcMs: () => roNow))
                    {
                        row.Run(r =>
                        {
                            r.WriteState("focus", "k", "set", roNow + 10, null, V(("process", "A")));
                            r.WriteState("focus", "k", "set", roNow + 35, null, V(("process", "B")));
                            r.WriteChannel(roNow + 40, "apps", 0);
                            r.WriteChannel(roNow + 15, "apps", 1);
                            r.WriteState("focus", "k", "set", roNow + 20, null, V(("process", "C")));
                            r.WriteChannel(roNow + 25, "apps", 0);
                            return 0;
                        }, observedThrough: roNow + 50);
                        var roCtx = SegmentFolder.LoadStreamContext([row.CurrentPath], roNow, roNow + 50);
                        var roSpans = SegmentFolder.FoldField([row.CurrentPath], roCtx, "focus", "process", roNow, roNow + 50, (r, i) => r.GetString(i), "?", "k");
                        Check(roSpans.Select(s => (s.Start - roNow, s.End - roNow, s.Value)).SequenceEqual([(10L, 20L, "A"), (20L, 25L, "C")]),
                            "clock rollback outage masks earlier observation permanently");
                    }

                    // Splitting combined (available=0, mode=notify) + later mode=poll must deduplicate cleanly on stitched read.
                    var splitChStore = new Store(Path.Combine(temp.FullName, "split-ch"));
                    var scNow = start;
                    string sc1, sc2;
                    using (var scw = new SegmentStreamWriter(splitChStore.Root, schema, "sc", clockUtcMs: () => scNow))
                    {
                        sc1 = scw.CurrentPath;
                        scw.Run(r =>
                        {
                            r.WriteChannel(scNow, "apps", 0, "notify", "denied");
                            r.WriteChannel(scNow + 5, "apps", mode: "poll");
                            return 0;
                        }, observedThrough: scNow + 10);
                        scNow = december;
                        scw.Run(r => 0, observedThrough: scNow + 10);
                        sc2 = scw.CurrentPath;
                    }
                    var scCtx = SegmentFolder.LoadStreamContext([sc1, sc2], start, december + 10);
                    Check(scCtx.Channels.Count(c => c.Name == "apps" && c.Available == 0) == 1 &&
                        scCtx.Channels.Count(c => c.Name == "apps" && c.Mode == "poll") == 1,
                        "stitched context deduplicates split combined channel carry");

                    // read_failed must record end_at=start_at so it does not leak into future unrelated windows.
                    var rfStore = new Store(Path.Combine(temp.FullName, "read-failed"));
                    var rfNow = start;
                    using (var rfw = new SegmentStreamWriter(rfStore.Root, schema, "rf", clockUtcMs: () => rfNow))
                    {
                        Throws<IOException>(() => rfw.Run<int>(_ => throw new IOException("boom"), failureScope: "apps"));
                        var later = SegmentFolder.LoadStreamContext([rfw.CurrentPath], rfNow + 20, rfNow + 30);
                        Check(later.Coverage.Count == 0, "read_failed point does not leak into later windows");
                        Valid(rfw.CurrentPath);
                    }

                    // External writer leaving observed_time_min/max NULL is backfilled before local append so checker passes.
                    var obsNullStore = new Store(Path.Combine(temp.FullName, "obs-null"));
                    var onNow = start;
                    using (var onw = new SegmentStreamWriter(obsNullStore.Root, schema, "on", clockUtcMs: () => onNow))
                    {
                        var p = onw.CurrentPath;
                        onw.Run(r => r.WriteEvent("visit", onNow + 10, V(("url", "a"))));
                        Sql(p, "UPDATE _segment SET observed_time_min=NULL, observed_time_max=NULL", true);
                        onw.Run(r => r.WriteEvent("visit", onNow + 20, V(("url", "b"))));
                        Valid(p);
                    }

                    // Stale .init built from r1 must be discarded when recovery advances pointer to r2.
                    var initRevStore = new Store(Path.Combine(temp.FullName, "init-rev"));
                    var irNow = start;
                    string ir1, ir2, irPtr;
                    using (var irw = new SegmentStreamWriter(initRevStore.Root, schema, "ir1", clockUtcMs: () => irNow))
                    {
                        ir1 = irw.CurrentPath;
                        irPtr = File.ReadAllText(initRevStore.SegmentPointerFile("facts", "browser"));
                        irw.Run(r => { r.SetProgress("cursor", "from-r1"); return r.WriteEvent("visit", irNow, V(("url", "a"))); });
                        irNow = december;
                        irw.Run(r => 0);
                        ir2 = irw.CurrentPath;
                    }
                    File.Move(ir2, ir2 + ".init");
                    var ir1r2 = ir1.Replace(".r1.", ".r2.");
                    File.Copy(ir1, ir1r2);
                    Store.SetReadOnly(ir1r2, false);
                    Sql(ir1r2, "UPDATE _segment SET revision=2; UPDATE _progress SET value_json='from-r2' WHERE scope='cursor'", true);
                    Store.SetReadOnly(ir1r2, true);
                    File.WriteAllText(initRevStore.SegmentPointerFile("facts", "browser"), irPtr);
                    using (var irw2 = new SegmentStreamWriter(initRevStore.Root, schema, "ir2", clockUtcMs: () => irNow))
                    {
                        Check(irw2.Run(r => r.GetProgress("cursor")) == "from-r2", "recovery discards stale r1 .init after advancing to r2");
                        Valid(irw2.CurrentPath);
                    }

                    // Multi-writer oversized carry shares BaseBytes via pointer, and channel-only stream rolls over by size.
                    var mwCarryStore = new Store(Path.Combine(temp.FullName, "mw-carry"));
                    var mcNow = start;
                    using (var mc1 = new SegmentStreamWriter(mwCarryStore.Root, schema, "m1", "p1", maxSegmentBytes: 60_000, clockUtcMs: () => mcNow))
                    using (var mc2 = new SegmentStreamWriter(mwCarryStore.Root, schema, "m2", "p2", maxSegmentBytes: 60_000, clockUtcMs: () => mcNow))
                    {
                        mc1.Run(r => r.WriteState("focus", "big", "set", mcNow, null, V(("window", new string('x', 70_000)))));
                        mc1.Run(r => 0); // rolls over to seg 2 with oversized carry
                        var seg2 = mc1.CurrentPath;
                        mc1.Run(r => r.WriteEvent("visit", mcNow + 1, V(("url", "a"))));
                        mc2.Run(r => r.WriteEvent("visit", mcNow + 2, V(("url", "b"))));
                        Check(mc2.CurrentPath == seg2, "peer writer inherits oversized carry baseBytes via pointer");
                    }
                    var chOnlyStore = new Store(Path.Combine(temp.FullName, "ch-only"));
                    var coNow = start;
                    using (var cow = new SegmentStreamWriter(chOnlyStore.Root, schema, "co", maxSegmentBytes: 60_000, clockUtcMs: () => coNow))
                    {
                        var before = cow.CurrentPath;
                        cow.Run(r =>
                        {
                            for (var i = 0; i < 4; i++) r.WriteChannel(coNow + i, "apps", i % 2, reason: new string('r', 20_000));
                            return 0;
                        });
                        cow.Run(r => r.WriteChannel(coNow + 10, "apps", 1));
                        Check(cow.CurrentPath != before, "channel-only stream still triggers size rollover");
                        Valid(before); Valid(cow.CurrentPath);
                    }

                    // GetState/GetStates must return defensive copies of BLOB fields so mutation + rollback cannot corrupt state.
                    var blobSchema = new StreamSchema("facts", "blobtest", [
                        new("item", ObservationKind.Continuous, IdentityScope.Device, true, "poll", "id", "Blob state", "Test", [
                            new("raw", "BLOB", "Payload bytes")])]);
                    var blobStore = new Store(Path.Combine(temp.FullName, "blob-copy"));
                    var blNow = start;
                    using (var blw = new SegmentStreamWriter(blobStore.Root, blobSchema, "bl", clockUtcMs: () => blNow))
                    {
                        blw.Run(r => r.WriteState("item", "k1", "set", blNow, "init", V(("raw", new byte[] { 1, 2, 3 }))));
                        Throws<InvalidOperationException>(() => blw.Run<int>(r =>
                        {
                            var s = (byte[])r.GetState("item", "k1")!.Values["raw"]!;
                            s[0] = 9;
                            var all = (byte[])r.GetStates("item")["k1"].Values["raw"]!;
                            all[1] = 8;
                            throw new InvalidOperationException("rollback");
                        }));
                        blNow = december;
                        blw.Run(r => { r.SuppressConfirm(); return 0; }, observedThrough: blNow + 10);
                        var carried = (byte[])SegmentFolder.FoldLatest([blw.CurrentPath], "item")["k1"].Values["raw"]!;
                        Check(carried.SequenceEqual(new byte[] { 1, 2, 3 }), "mutating GetState/GetStates BLOB after rollback does not corrupt carry");
                        Check((long)Sql(blw.CurrentPath, "SELECT confirmed_until_at FROM _runs")! == start,
                            "SuppressConfirm does not advance confirmed_until_at");
                        Valid(blw.CurrentPath);
                    }
                    using (var blw2 = new SegmentStreamWriter(blobStore.Root, blobSchema, "bl2", clockUtcMs: () => blNow))
                    {
                        blw2.Run(r => { r.SuppressConfirm(); return 0; }, observedThrough: blNow + 20);
                        Check((long)Sql(blw2.CurrentPath, "SELECT count(*) FROM _runs WHERE run=2 AND confirmed_until_at IS NULL")! == 1,
                            "SuppressConfirm on first round keeps confirmed_until_at NULL");
                        Valid(blw2.CurrentPath);
                    }
                }
            }

            Console.WriteLine("PASS: segment contract, rollover, recovery, snapshot reconciliation, stream folding and CLI");

            SegmentStreamWriter Writer(string? id = null) => new(store.Root, schema, "fixture", id, clockUtcMs: () => now, shouldCarry: (_, key, _) => key != "finished");
            IReadOnlyList<FoldedSpan<string>> Spans(string[] paths, string field, long from, long to) =>
                SegmentFolder.FoldField(paths, SegmentFolder.LoadStreamContext(paths, from, to), "focus", field, from, to, (r, i) => r.GetString(i), "?", "front");
        }
        finally { DeleteFixture(temp); }

        static void CarryFields(string root, long start)
        {
            var size = new FieldSpec("size", "INTEGER", "file size", Unit: "B");
            var used = new FieldSpec("used", "INTEGER", "used bytes", Unit: "B", Together: "space");
            var free = new FieldSpec("free", "INTEGER", "free bytes", Unit: "B", Together: "space");
            var kind = new KindSpec("item", ObservationKind.Sampled, IdentityScope.Device, true, "poll", "id", "", "",
                [size, used, free], HasCleared: true);

            foreach (var (change, field) in new[] { ("type", size with { SqlType = "REAL" }), ("unit", size with { Unit = "KiB" }) })
            {
                var (first, path) = Roll(change, [field, used, free]);
                Check(Sql(path, "SELECT count(*) FROM item WHERE op='carry' AND size IS NULL AND unknown IS NULL AND cleared IS NULL") is 3L &&
                    Sql(path, "SELECT count(*) FROM _confirmed WHERE field='size'") is 0L &&
                    Sql(path, "SELECT used FROM item WHERE key='known'") is 2L, $"{change} change drops values and markers but keeps objects and compatible fields");
                var folded = SegmentFolder.FoldLatest([first, path], "item");
                Check(!folded["known"].Values.ContainsKey("size") && folded["known"].LastObservation("size") is null &&
                    folded["known"].Values["used"] is 2L && !folded["unknown"].Unknown.Contains("size") &&
                    !folded["cleared"].Values.ContainsKey("size"), $"{change} change also drops stale values across FoldLatest");
            }
            var (descFirst, described) = Roll("description", [size with { Description = "bytes on disk" }, used, free]);
            Check(Sql(described, "SELECT size FROM item WHERE key='known'") is 5L &&
                Sql(described, "SELECT count(*) FROM _confirmed WHERE field='size' AND inherited=1") is 1L &&
                SegmentFolder.FoldLatest([descFirst, described], "item")["known"].Values["size"] is 5L,
                "description change keeps values and confirmations");
            var (groupFirst, grouped) = Roll("together", [size, used with { Unit = "KiB" }, free]);
            var groupedFolded = SegmentFolder.FoldLatest([groupFirst, grouped], "item")["known"];
            Check(Sql(grouped, "SELECT size FROM item WHERE key='known' AND used IS NULL AND free IS NULL") is 5L &&
                Sql(grouped, "SELECT count(*) FROM _confirmed WHERE field='free'") is 0L &&
                groupedFolded.Values["size"] is 5L && !groupedFolded.Values.ContainsKey("used") && !groupedFolded.Values.ContainsKey("free"),
                "one incompatible member drops its entire together group");

            foreach (var changed in new FieldSpec[][] { [size, used], [size, used with { Together = "" }, free] })
            {
                var (first, next) = Roll("membership-" + changed.Length, changed);
                Check(Sql(next, "SELECT used IS NULL FROM item WHERE key='known'") is 1L &&
                    SegmentFolder.FoldLatest([first, next], "item")["known"].Values.Keys.SequenceEqual(["size"]),
                    "changing together membership invalidates surviving siblings");
            }

            (string First, string Next) Roll(string change, FieldSpec[] fields)
            {
                var store = Path.Combine(root, "carry-" + change);
                var schema = new StreamSchema("facts", "fixture", [kind]);
                string firstPath;
                using (var writer = new SegmentStreamWriter(store, schema, "fixture", clockUtcMs: () => start))
                {
                    firstPath = writer.CurrentPath;
                    writer.Run(r =>
                    {
                        r.WriteState("item", "known", "set", start, null, V(("size", 5L), ("used", 2L), ("free", 3L)));
                        r.ConfirmField("item", "known", "size", null, start + 1);
                        r.ConfirmField("item", "known", "free", null, start + 1);
                        r.WriteState("item", "unknown", "set", start, null, unknownFields: ["size"]);
                        return r.WriteState("item", "cleared", "set", start, null, clearedFields: ["size"]);
                    });
                }
                var updated = schema with { Kinds = [kind with { Fields = fields }] };
                using var next = new SegmentStreamWriter(store, updated, "fixture", clockUtcMs: () => start + 2);
                Valid(next.CurrentPath);
                return (firstPath, next.CurrentPath);
            }
        }

        static void Confirmations(string root, long start, long nextMonth)
        {
            var clock = start;
            using var a = new SegmentStreamWriter(root, XSchema.Schema, "test", "a", clockUtcMs: () => clock);
            using var b = new SegmentStreamWriter(root, XSchema.Schema, "test", "b", clockUtcMs: () => clock);
            var path = a.CurrentPath;
            long Read(string sql) => (long)Sql(path, sql)!;
            long Version() => Read("SELECT write_version FROM _segment");
            var version = Version();
            a.Run(r => { r.SuppressConfirm(); return 0; });
            Check(Version() == version && Read("SELECT count(confirmed_until_at) FROM _runs") == 0,
                "a suppressed, empty round leaves both versions and heartbeats alone");
            var liked = a.Run(r =>
            {
                var seq = r.WriteState("engagement", "a/p", "set", start + 4, null, V(("requested_at", (int)start), ("liked", 1L)));
                r.WriteState("engagement", "a/p", "set", start + 4, null, V(("requested_at", start + 2), ("bookmarked", 1L)));
                Check(r.GetState("engagement", "a/p")!.LastObservation("liked")?.RequestedAt == start,
                    "the initial request belongs to the value row even before SQLite normalizes integers");
                return seq;
            });
            var max = Read("SELECT seq_max FROM _segment");
            Check(Version() == ++version, "two rows advance the write version once");
            b.Run(r =>
            {
                r.ConfirmField("engagement", "a/p", "liked", start - 1, start + 10);
                Check(r.GetState("engagement", "a/p")!.LastObservation("liked") == new FieldObservation(start, start + 4, a.RunId),
                    "a late response cannot supersede the initial request");
                r.ConfirmField("engagement", "a/p", "liked", start + 6, start + 7);
                return 0;
            }, confirm: false);
            Check(Version() == ++version && Read("SELECT seq_max FROM _segment") == max, "confirm-only commit");
            b.Run(r =>
            {
                r.ConfirmField("engagement", "a/p", "liked", start + 8, start + 9);
                r.ConfirmField("engagement", "a/p", "liked", start + 8, start + 8);
                r.ConfirmField("engagement", "a/p", "liked", start + 7, start + 12);
                return 0;
            }, confirm: false);
            var last = new FieldObservation(start + 8, start + 9, b.RunId);
            Check(Version() == ++version && Read("SELECT count(*) FROM _confirmed") == 1 &&
                Read("SELECT value_seq FROM _confirmed") == liked && Read("SELECT observed_time_max FROM _segment") == last.ObservedAt,
                "confirmation updates in place, ordered by request then observation");
            Throws<OperationCanceledException>(() => a.Run<int>(r =>
            {
                Check(r.GetState("engagement", "a/p")!.LastObservation("liked") == last, "peer refresh without seq change");
                r.ConfirmField("engagement", "a/p", "liked", null, start + 20);
                throw new OperationCanceledException();
            }));
            Check(Version() == version && Read("SELECT observed_at FROM _confirmed") == last.ObservedAt, "rollback preserves version and confirmation");
            a.Run(r =>
            {
                Check(r.GetState("engagement", "a/p")!.LastObservation("liked") == last, "rollback discards pending confirmations");
                r.SetProgress("before-rollover", "1");
                r.SuppressConfirm();
                return 0;
            });
            Check(Version() == ++version, "progress-only commit");
            b.Run(r => { r.ConfirmField("engagement", "a/p", "bookmarked", null, start + 11); return 0; });
            version = Version();
            b.Stop();
            Check(Version() == ++version, "stop advances version");
            clock = nextMonth;
            a.Run(r =>
            {
                var state = r.GetState("engagement", "a/p")!;
                Check(state.LastObservation("liked") == last &&
                    state.LastObservation("bookmarked") == new FieldObservation(null, start + 11, b.RunId),
                    "carry remaps both confirmations, including the final update from a stopped peer");
                return 0;
            });
            Valid(path);
            void DamageConfirmation(string update, string expected)
            {
                var copy = Path.Combine(root, Guid.NewGuid() + ".sqlite");
                File.Copy(path, copy);
                Store.SetReadOnly(copy, false);
                Sql(copy, "PRAGMA foreign_keys=OFF; " + update, true);
                Check(SegmentChecker.Check(copy).Errors.Any(e => e.Contains(expected)), update);
            }
            DamageConfirmation("UPDATE _confirmed SET observed_at=-1", "_confirmed");
            DamageConfirmation("UPDATE _confirmed SET confirmed_run=123456", "confirmed_run");
            DamageConfirmation("UPDATE _confirmed SET value_seq=123456", "value_seq");
            DamageConfirmation("UPDATE _confirmed SET field='missing'", "_confirmed field");
            DamageConfirmation("UPDATE _confirmed SET field='reposted'", "_confirmed field");
            DamageConfirmation($"UPDATE _confirmed SET requested_at={start - 1} WHERE field='liked'", "_confirmed order");
            DamageConfirmation($"UPDATE _confirmed SET requested_at={start},observed_at={start + 3} WHERE field='liked'", "_confirmed order");
            DamageConfirmation("UPDATE _confirmed SET inherited=1", "_confirmed.inherited");
            path = a.CurrentPath;
            Check(Read($"""
                SELECT count(*) FROM engagement e JOIN _confirmed c ON e.seq=c.value_seq JOIN _runs r ON c.confirmed_run=r.run
                WHERE e.op='carry' AND c.inherited=1 AND e.at={start + 4} AND e.run={a.RunId} AND r.stopped_at IS NOT NULL AND
                    ((e.liked=1 AND c.field='liked' AND e.requested_at={start}) OR
                     (e.bookmarked=1 AND c.field='bookmarked' AND e.requested_at={start + 2}))
                """) == 2, "same-millisecond requests retain distinct requested_at and original run");
            a.Run(r =>
            {
                // An extension can deliver a pre-rollover observation after the new segment opened.
                r.ConfirmField("engagement", "a/p", "bookmarked", null, start + 12);
                r.WriteState("engagement", "a/p", "set", clock, null, V(("liked", 0L), ("requested_at", clock)));
                r.ConfirmField("engagement", "a/p", "liked", clock + 1, clock + 2);
                return 0;
            });
            Check(Read("SELECT count(*) FROM _confirmed WHERE inherited=0") == 2 &&
                Read("SELECT observed_at FROM _confirmed WHERE field='bookmarked' AND inherited=0") == start + 12,
                "both a new confirmation on a carry and one on a set row are local");
            Check(Read("SELECT count(*) FROM _confirmed WHERE field='liked'") == 2 &&
                Read("SELECT min(observed_at) FROM _confirmed WHERE field='liked'") == last.ObservedAt,
                "changing a value freezes its previous confirmation");
            Valid(path);
        }

        static void Valid(string path)
        {
            var result = SegmentChecker.Check(path);
            Check(result.Valid, $"{path}: {string.Join(", ", result.Errors)}");
        }
        static Dictionary<string, object?> V(params (string Field, object? Value)[] values) => values.ToDictionary(p => p.Field, p => p.Value);
        static object? Sql(string path, string sql, bool write = false)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Pooling = false,
                Mode = write ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly
            }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            return cmd.Scalar(sql);
        }
        async Task Cli(string path, bool json, int expected)
        {
            using var output = new StringWriter();
            string[] command = ["check", "segment", path, .. json ? new[] { "--json" } : []];
            var code = args.Length == 1
                ? await RunProcess.Run(args[0], command, output, CancellationToken.None, preserveExitCode: true)
                : await RunProcess.Run(RunProcess.Dotnet, ["Host/Cli/bin/Debug/net11.0/orisumi.dll", .. command],
                    output, CancellationToken.None, preserveExitCode: true);
            Check(code == expected, $"CLI {path}: {code} {output}");
            if (!json) Check(output.ToString().StartsWith("OK "), "text output");
            else
            {
                using var result = JsonDocument.Parse(output.ToString());
                var root = result.RootElement;
                Check(root.EnumerateObject().Select(p => p.Name).SequenceEqual(["valid", "path", "segment", "errors"]) &&
                    root.GetProperty("valid").GetBoolean() == (expected == 0) && root.GetProperty("path").GetString() == path &&
                    (root.GetProperty("errors").GetArrayLength() == 0) == (expected == 0), "check segment JSON result");
                if (expected != 0) return;
                var segment = root.GetProperty("segment");
                Check(segment.EnumerateObject().Select(p => p.Name).SequenceEqual([
                    "category", "stream", "source", "segment_no", "revision", "schema_hash", "sealed_at", "seq_min", "seq_max"]) &&
                    segment.GetProperty("stream").GetString() == Path.GetFileName(Path.GetDirectoryName(path)), "segment JSON metadata");
            }
        }
        static void Throws<T>(Action call) where T : Exception
        {
            try { call(); } catch (T) { return; }
            throw new Exception($"Expected {typeof(T).Name}");
        }
    }
}
