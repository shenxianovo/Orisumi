using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Capture.Segments;

public sealed class SegmentStreamWriter : IDisposable
{
    private readonly Store store;
    private readonly StreamSchema schema;
    private readonly Dictionary<string, KindSpec> kinds;
    private readonly string schemaHash, pointerPath, gatePath, collectorIdentity;
    private readonly HostIdentity host;
    private DatabaseHost binding;
    private readonly FileStream writerLock;
    private readonly Func<long> clock;
    private readonly Func<string, string, IReadOnlyDictionary<string, object?>, bool> shouldCarry;
    private readonly long maxBytes;
    private readonly bool scopedWriter, resumable;
    private readonly object sync = new();
    private bool stopped;
    private string? cachedPath;
    private long cachedSeq, cachedWriteVersion, priorSeq, priorRun;
    private Dictionary<string, Dictionary<string, SegmentState>> live = [];
    private HashSet<(long Run, string Channel)> unavailableChannels = [];

    public string StreamId { get; private set; } = "";
    public string CurrentPath { get; private set; } = "";
    public long RunId { get; }
    public bool Resumed { get; }

    public SegmentStreamWriter(string store, StreamSchema schema, string collectorIdentity, string? lockIdentity = null,
        string? configJson = null, long maxSegmentBytes = 128L * 1024 * 1024, Func<long>? clockUtcMs = null,
        Func<string, string, IReadOnlyDictionary<string, object?>, bool>? shouldCarry = null, bool resumable = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegmentBytes, 1);
        this.store = new(store);
        SegmentContract.RequireCurrent(this.store);
        this.schema = schema;
        this.collectorIdentity = collectorIdentity;
        schemaHash = schema.SchemaHash;
        kinds = schema.Kinds.ToDictionary(k => k.Name);
        clock = clockUtcMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        this.shouldCarry = shouldCarry ?? ((_, _, _) => true);
        maxBytes = maxSegmentBytes;
        scopedWriter = lockIdentity != null;
        this.resumable = resumable;
        host = HostIdentity.Read();
        binding = new(host.Platform, host.HardwareUuid, host.MachineGuid);
        var prefix = $"{schema.Category}.{schema.Source}";
        pointerPath = this.store.SegmentPointerFile(schema.Category, schema.Source);
        gatePath = this.store.LockFile(prefix);
        if (lockIdentity != null && (lockIdentity.Length == 0 || lockIdentity.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))))
            throw new ArgumentException("Invalid writer lock identity");
        var path = this.store.LockFile(prefix + (lockIdentity == null ? "" : "." + lockIdentity) + ".writer");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        writerLock = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using var gate = Store.WaitLock(gatePath);
            var now = clock();
            using var db = OpenCurrent(now, starting: true);
            using var cmd = db.CreateCommand();
            var latest = Math.Max(priorRun, (long)cmd.Scalar("SELECT coalesce(max(run),0) FROM _runs")!);
            var hostJson = JsonSerializer.Serialize(host, SegmentJson.Default.HostIdentity);
            // One observation can outlive the process. A new version, boot or system starts another run.
            Resumed = resumable && cmd.Scalar("""
                SELECT 1 FROM _runs WHERE run=$p0 AND stopped_at IS NULL AND collector_identity=$p1 AND host_json=$p2 AND config_json IS $p3
                """, latest, collectorIdentity, hostJson, configJson) != null;
            RunId = Resumed ? latest : checked(latest + 1);
            // The earlier process left it open on purpose. It ended with its last confirmed round.
            if (!Resumed)
                cachedWriteVersion = Commit(db, write =>
                {
                    if (resumable)
                        write.Execute("UPDATE _runs SET stopped_at=coalesce(confirmed_until_at,started_at),stop_reason='completed' WHERE run=$p0 AND stopped_at IS NULL", latest);
                    write.Execute("INSERT INTO _runs(run,started_at,collector_identity,host_json,config_json) VALUES($p0,$p1,$p2,$p3,$p4)",
                        RunId, now, collectorIdentity, hostJson, configJson);
                });
        }
        catch { writerLock.Dispose(); throw; }
    }

    public T Run<T>(Func<SegmentRound, T> capture, long? observedThrough = null, bool confirm = true, string? failureScope = null)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            using var gate = Store.WaitLock(gatePath);
            using var db = OpenCurrent(clock());
            T result = default!;
            try
            {
                Write(db, round => result = capture(round), confirm, observedThrough);
                return result;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                try
                {
                    var failAt = clock();
                    Write(db, r => r.WriteCoverage(failureScope ?? schema.Source, "read", failAt, failAt, "read_failed", error.Message), false, null);
                }
                catch (Exception) { /* Preserve the original error if the store cannot record it. */ }
                throw;
            }
        }
    }

    public void RecordReadFailure(Exception error, string? scope = null)
    {
        try
        {
            var at = clock();
            Run(r => r.WriteCoverage(scope ?? schema.Source, "read", at, at, "read_failed", error.Message), confirm: false);
        }
        catch (Exception) { /* Preserve the original read failure. */ }
    }

    private static long Commit(SqliteConnection db, Action<SqliteCommand> write)
    {
        long version = 0;
        db.Transaction(cmd =>
        {
            // A replay may suppress the heartbeat and write nothing. Progress and confirmation writes still count.
            var before = cmd.Scalar("SELECT total_changes()");
            write(cmd);
            version = (long)(cmd.Scalar("UPDATE _segment SET write_version=write_version+1 WHERE total_changes()<>$p0 RETURNING write_version", before)
                ?? cmd.Scalar("SELECT write_version FROM _segment")!);
        });
        return version;
    }

    private void Write(SqliteConnection db, Action<SegmentRound> capture, bool confirm, long? observedThrough)
    {
        SegmentRound? round = null;
        cachedWriteVersion = Commit(db, cmd =>
        {
            round = new(cmd, kinds, RunId, cachedSeq, schema.Source, collectorIdentity, clock, live, unavailableChannels, scopedWriter);
            capture(round);
            round.SaveBounds();
            if (confirm && !round.ConfirmSuppressed) cmd.Execute("UPDATE _runs SET confirmed_until_at=$p0 WHERE run=$p1", observedThrough ?? clock(), RunId);
        });
        round!.Publish();
        cachedSeq = round.LastWritten ?? cachedSeq;
    }

    public void Stop(Exception? error = null)
    {
        lock (sync)
        {
            if (stopped) return;
            try
            {
                using var gate = Store.WaitLock(gatePath);
                using var db = OpenCurrent(clock(), stopping: true);
                Commit(db, cmd => cmd.Execute("UPDATE _runs SET stopped_at=$p0,stop_reason=$p1,error=$p2 WHERE run=$p3",
                    clock(), error == null ? "completed" : "failed", error?.Message, RunId));
            }
            finally { stopped = true; writerLock.Dispose(); }
        }
    }

    // A resumable run stays open for the next process. Only Stop ends it.
    public void Dispose()
    {
        if (!resumable) { Stop(); return; }
        lock (sync)
        {
            if (stopped) return;
            stopped = true;
            writerLock.Dispose();
        }
    }

    private void Point(string path, long baseBytes = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(pointerPath)!);
        File.WriteAllText(pointerPath + ".tmp", JsonSerializer.Serialize(new SegmentPointer(StreamId, Path.GetFileName(path),
            binding.Platform, binding.HardwareUuid, binding.MachineGuid, baseBytes), StoreJson.Default.SegmentPointer));
        AtomicFile.Replace(pointerPath + ".tmp", pointerPath);
    }

    private string DirectoryPath => store.StreamDirectory(schema.Category, schema.Source, StreamId);
    private string PathFor(SegmentFileName file) => store.SegmentFile(schema.Category, schema.Source, StreamId, file);
    private static DateOnly Month(long now)
    {
        var utc = DateTimeOffset.FromUnixTimeMilliseconds(now);
        return new(utc.Year, utc.Month, 1);
    }

    // Each connection lives inside the stream gate. Another profile can therefore checkpoint, close and
    // rename files even on Windows. The lifetime writer lock separately excludes duplicate profile writers.
    private SqliteConnection OpenCurrent(long now, bool starting = false, bool stopping = false)
    {
        var pointer = Store.ReadSegmentPointer(pointerPath);
        if (starting && (pointer == null || !DatabaseHost.FromPointer(pointer).IsThisHost(host) ||
            !store.Segments(schema.Category, schema.Source, pointer.StreamId)
                .Any(s => s.File.SegmentNo >= SegmentFileName.Parse(pointer.FileName)!.Value.SegmentNo)))
        {
            StreamId = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(DirectoryPath);
            CurrentPath = CreateSegment(new(1, Month(now)), now, null, 0);
            Point(CurrentPath, Size(CurrentPath));
        }
        else
        {
            if (pointer == null || (!starting && StreamId != pointer.StreamId)) throw new InvalidDataException($"Stream pointer changed: {pointerPath}");
            binding = DatabaseHost.FromPointer(pointer);
            StreamId = pointer.StreamId;
            var file = SegmentFileName.Parse(pointer.FileName)!.Value;
            var pointerBaseBytes = pointer.BaseBytes;
            CurrentPath = PathFor(file);
            var segments = Store.ListSegments(DirectoryPath);
            // If an offline rewriter replaced a sealed segment with a higher revision, advance before continuing
            // and discard any staged successor built from the superseded revision.
            var advancedRevision = false;
            var latestSame = segments.Where(s => s.File.SegmentNo == file.SegmentNo).LastOrDefault();
            if (latestSame.Path != null && latestSame.File.Revision > file.Revision)
            {
                if (File.Exists(CurrentPath) && Inspect(CurrentPath, file).Sealed == null)
                    throw new InvalidDataException($"Superseded unsealed segment: {CurrentPath}");
                file = latestSame.File;
                CurrentPath = latestSame.Path;
                pointerBaseBytes = 0;
                advancedRevision = true;
            }
            if (!File.Exists(CurrentPath)) throw new InvalidDataException($"Missing pointed segment: {CurrentPath}");
            var info = Inspect(CurrentPath, file);
            if (advancedRevision) Point(CurrentPath);
            if (info.Sealed != null || starting)
            {
                foreach (var group in segments.Where(s => s.File.SegmentNo > file.SegmentNo)
                    .GroupBy(s => s.File.SegmentNo))
                {
                    var successor = group.Last();
                    if (group.Key != file.SegmentNo + 1 || info.Sealed == null)
                        throw new InvalidDataException($"Unexpected successor: {successor.Path}");
                    FinishSealing(CurrentPath);
                    file = successor.File;
                    info = Inspect(successor.Path, file);
                    pointerBaseBytes = 0;
                    Point(successor.Path);
                    CurrentPath = successor.Path;
                }
                if (info.Sealed != null)
                {
                    FinishSealing(CurrentPath);
                    if (advancedRevision)
                    {
                        foreach (var stale in Directory.EnumerateFiles(DirectoryPath, "*.sqlite.init"))
                            if (SegmentFileName.Parse(Path.GetFileNameWithoutExtension(stale)) is { } nextInit &&
                                nextInit.SegmentNo == file.SegmentNo + 1)
                                DeleteStaging(stale);
                    }
                    else if (RecoverStaging(file) is { } staged)
                    {
                        file = staged;
                        CurrentPath = PathFor(file);
                        info = Inspect(CurrentPath, file);
                        pointerBaseBytes = Size(CurrentPath);
                        Point(CurrentPath, pointerBaseBytes);
                    }
                }
            }
            bool changedSchema = info.Hash != schemaHash;
            if (changedSchema && !starting && !stopping) throw new InvalidOperationException("Stream schema changed during this run");
            bool mustRollover = info.Sealed != null || (!stopping && changedSchema);
            bool sizeExceeded = false;
            if (!stopping && !mustRollover && Month(now) <= file.Month)
            {
                var effectiveLimit = pointerBaseBytes >= maxBytes ? checked(pointerBaseBytes + maxBytes) : maxBytes;
                if (Size(CurrentPath) + Size(CurrentPath + "-wal") >= effectiveLimit)
                    sizeExceeded = HasNonCarryWrites(CurrentPath);
            }
            bool voluntaryRollover = !stopping && !mustRollover && (Month(now) > file.Month || sizeExceeded);
            if (mustRollover || voluntaryRollover)
            {
                bool sealedOk;
                if (info.Sealed == null) sealedOk = TrySeal(CurrentPath, now, mandatory: mustRollover);
                else { FinishSealing(CurrentPath); sealedOk = true; }
                if (sealedOk)
                {
                    var next = new SegmentFileName(file.SegmentNo + 1, Month(now) > file.Month ? Month(now) : file.Month);
                    var lastSeq = HighWater(file.SegmentNo + 1).Seq;
                    CurrentPath = CreateSegment(next, now, CurrentPath, lastSeq);
                    Point(CurrentPath, Size(CurrentPath));
                }
            }
        }

        var db = SegmentDb.Open(CurrentPath, writable: true);
        try
        {
            if (starting)
            {
                using var modeCmd = db.CreateCommand();
                modeCmd.Execute("PRAGMA journal_mode=WAL");
            }
            if (!stopping) Refresh(db);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private (long? Sealed, string Hash) Inspect(string path, SegmentFileName file, bool staged = false)
    {
        using var db = staged ? SegmentDb.Open(path, immutable: true) : SegmentDb.Inspect(path);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT sealed_at,schema_hash,segment_no,stream_id,category,source,revision,contract_version,platform,hardware_uuid,machine_guid FROM _segment";
        using var row = cmd.ExecuteReader();
        if (!row.Read() || row.GetString(3) != StreamId || row.GetString(4) != schema.Category || row.GetString(5) != schema.Source ||
            row.GetInt64(2) != file.SegmentNo || row.GetInt64(6) != file.Revision ||
            row.GetString(8) != binding.Platform || row.Text(9) != binding.HardwareUuid || row.Text(10) != binding.MachineGuid)
            throw new InvalidDataException($"Segment identity mismatch: {path}");
        SegmentContract.CheckVersion(row.GetInt64(7), path);
        SegmentContract.CheckDeclarations(db, path, schema.Category, schema.Source);
        return (row.Number(0), row.GetString(1));
    }

    private SegmentFileName? RecoverStaging(SegmentFileName predecessor)
    {
        foreach (var temp in Directory.EnumerateFiles(DirectoryPath, "*.sqlite.init"))
        {
            if (SegmentFileName.Parse(Path.GetFileNameWithoutExtension(temp)) is not { } next ||
                next.SegmentNo != predecessor.SegmentNo + 1) continue;
            bool committed;
            using (var db = SegmentDb.Open(temp, writable: true))
            using (var cmd = db.CreateCommand())
            {
                // SQLite rolls back an interrupted CREATE transaction on open. The handoff and
                // its metadata are committed together, so _segment is also the completion marker.
                committed = cmd.Scalar("SELECT 1 FROM sqlite_schema WHERE name='_segment' AND type='table'") != null;
                if (committed) cmd.Execute("PRAGMA journal_mode=WAL");
            }
            if (!committed) { DeleteStaging(temp); continue; }
            Inspect(temp, next, staged: true);
            File.Move(temp, PathFor(next));
            return next;
        }
        return null;
    }

    private static void DeleteStaging(string path)
    {
        foreach (var suffix in new[] { "-journal", "-wal", "-shm", "" }) File.Delete(path + suffix);
    }

    private static long Size(string path) => new FileInfo(path) is { Exists: true } f ? f.Length : 0;

    private bool HasNonCarryWrites(string path)
    {
        using var db = SegmentDb.Open(path);
        using var cmd = db.CreateCommand();
        if (cmd.Scalar("SELECT 1 FROM _coverage LIMIT 1") != null) return true;
        // Carry writes at most two channel rows per (run, name): latest available and latest mode.
        if (cmd.Scalar("SELECT 1 FROM channel GROUP BY run,name HAVING count(*) > 2 LIMIT 1") != null) return true;
        foreach (var kind in schema.Kinds)
        {
            var table = SegmentDb.Identifier(kind.Name);
            var sql = kind.Shape == KindShape.Event
                ? $"SELECT 1 FROM {table} LIMIT 1"
                : $"SELECT 1 FROM {table} WHERE op != 'carry' LIMIT 1";
            if (cmd.Scalar(sql) != null) return true;
        }
        return false;
    }

    // Switch out of WAL before writing sealed_at so readers never observe sealed_at != NULL on a WAL file,
    // and voluntary rollovers can defer cleanly when a long-running reader holds the hot segment.
    private static bool TrySeal(string path, long now, bool mandatory)
    {
        var committedSeal = false;
        var switchedDelete = false;
        try
        {
            using (var old = SegmentDb.Open(path, writable: true))
            using (var cmd = old.CreateCommand())
            {
                if (!mandatory) cmd.Execute("PRAGMA busy_timeout=200");
                cmd.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
                if (cmd.Scalar("PRAGMA journal_mode=DELETE") as string != "delete")
                {
                    if (!mandatory) return false;
                    throw new IOException($"Cannot seal {path}");
                }
                switchedDelete = true;
                if (!mandatory) cmd.Execute("PRAGMA busy_timeout=3000");
                try { cmd.Execute("VACUUM"); }
                catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6)
                {
                    // Skip optional compaction when busy; committing sealed_at last avoids concurrent readers seeing sealed_at mid-VACUUM.
                }
                Commit(old, write =>
                {
                    UpdateSequenceBounds(write);
                    write.Execute("UPDATE _segment SET sealed_at=$p0", now);
                });
                committedSeal = true;
            }
            Store.SetReadOnly(path, true);
            return true;
        }
        catch (SqliteException e) when (!mandatory && !committedSeal && e.SqliteErrorCode is 5 or 6)
        {
            if (switchedDelete)
            {
                try
                {
                    using var restore = SegmentDb.Open(path, writable: true);
                    using var cmd = restore.CreateCommand();
                    cmd.Execute("PRAGMA journal_mode=WAL");
                }
                catch { /* Restored on next startup if needed. */ }
            }
            return false;
        }
    }

    private static void FinishSealing(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)) return;
        // TrySeal commits sealed_at after compaction. Peers may already hold these exact bytes.
        using (var db = SegmentDb.Open(path))
        using (var cmd = db.CreateCommand())
            if (cmd.Scalar("PRAGMA journal_mode") is not "delete" || Size(path + "-wal") > 0)
                throw new IOException($"Cannot seal {path}");
        Store.SetReadOnly(path, true);
    }

    // Empty segments, or segments containing only carries from earlier runs, cannot by themselves
    // supply a stream-wide high water mark. Historical headers and run PK lookups are sufficient.
    private (long Seq, long Run) HighWater(int before)
    {
        long seq = 0, run = 0;
        foreach (var (path, _) in Store.ListSegments(DirectoryPath).Where(s => s.File.SegmentNo < before)
            .GroupBy(s => s.File.SegmentNo).Select(g => g.Last()))
        {
            using var db = SegmentDb.Open(path);
            using var cmd = db.CreateCommand();
            var segMax = cmd.Scalar("SELECT seq_max FROM _segment") as long? ?? ComputeSequenceBounds(cmd).Max ?? 0;
            seq = Math.Max(seq, segMax);
            run = Math.Max(run, cmd.Scalar("SELECT max(run) FROM _runs") as long? ?? 0);
        }
        return (seq, run);
    }

    private void Refresh(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        var switched = cachedPath != CurrentPath;
        if (switched)
        {
            UpdateSequenceBounds(cmd);
            (priorSeq, priorRun) = HighWater(SegmentFileName.Parse(Path.GetFileName(CurrentPath))!.Value.SegmentNo);
            cachedSeq = priorSeq;
            live = schema.Kinds.Where(k => k.Shape == KindShape.State).ToDictionary(k => k.Name, _ => new Dictionary<string, SegmentState>());
            unavailableChannels = [];
            cachedPath = CurrentPath;
        }
        cmd.CommandText = "SELECT seq_max, observed_time_min, observed_time_max, write_version FROM _segment";
        long? headerMax, obsMin, obsMax;
        long version;
        using (var row = cmd.ExecuteReader())
        {
            row.Read();
            headerMax = row.Number(0);
            obsMin = row.Number(1);
            obsMax = row.Number(2);
            version = row.GetInt64(3);
        }
        if (!switched && (headerMax == null || obsMin == null || obsMax == null))
        {
            headerMax = UpdateSequenceBounds(cmd).Max;
            version = (long)cmd.Scalar("SELECT write_version FROM _segment")!;
        }
        var max = Math.Max(priorSeq, headerMax ?? 0);
        if (!switched && max == cachedSeq)
        {
            if (version == cachedWriteVersion) return;
            // No state or channel rows were appended. Only confirmations can change the live values' provenance.
            foreach (var (name, states) in live) StatePatch.RefreshConfirmations(db, kinds[name], states);
            cachedWriteVersion = version;
            return;
        }
        var channels = new ChannelHistory();
        channels.Append(db);
        foreach (var (name, states) in live)
        {
            var spec = kinds[name];
            StatePatch.Replay(db, spec, states, cachedSeq);
            channels.Apply(states, spec.Fields);
        }
        unavailableChannels = channels.Groups.Where(g => g.Value.LastOrDefault(c => c.Available.HasValue)?.Available == 0)
            .Select(g => g.Key).ToHashSet();
        cachedSeq = Math.Max(cachedSeq, max);
        cachedWriteVersion = version;
    }

    private static (long? Min, long? Max, long? ObsMin, long? ObsMax) ComputeSequenceBounds(SqliteCommand cmd)
    {
        // External writers may leave optional sequence/time bounds NULL. Primary-key seeks cover every
        // payload table even when the previous schema differs from the one opening this stream.
        cmd.CommandText = "SELECT name FROM _kinds";
        var tables = new List<string> { "_coverage", "channel" };
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) tables.Add(rows.GetString(0));
        long? min = null, max = null;
        var obsMin = cmd.Scalar("SELECT min(observed_at) FROM _confirmed") as long?;
        var obsMax = cmd.Scalar("SELECT max(observed_at) FROM _confirmed") as long?;
        foreach (var name in tables)
        {
            var table = SegmentDb.Identifier(name);
            if (cmd.Scalar($"SELECT min(seq) FROM {table}") is not long first) continue;
            var last = (long)cmd.Scalar($"SELECT max(seq) FROM {table}")!;
            min = Math.Min(min ?? first, first);
            max = Math.Max(max ?? last, last);
            var timeCol = name == "_coverage" ? "start_at" : "at";
            if (cmd.Scalar($"SELECT min({timeCol}) FROM {table}") is long firstObs)
            {
                var lastObs = (long)cmd.Scalar($"SELECT max({timeCol}) FROM {table}")!;
                obsMin = Math.Min(obsMin ?? firstObs, firstObs);
                obsMax = Math.Max(obsMax ?? lastObs, lastObs);
            }
        }
        return (min, max, obsMin, obsMax);
    }

    private static (long? Min, long? Max, long? ObsMin, long? ObsMax) UpdateSequenceBounds(SqliteCommand cmd)
    {
        var bounds = ComputeSequenceBounds(cmd);
        cmd.Execute("""
            UPDATE _segment SET seq_min=$p0, seq_max=$p1, write_version=write_version+$p4,
              observed_time_min=CASE WHEN $p2 IS NULL THEN observed_time_min ELSE min(coalesce(observed_time_min,$p2),$p2) END,
              observed_time_max=CASE WHEN $p3 IS NULL THEN observed_time_max ELSE max(coalesce(observed_time_max,$p3),$p3) END
            WHERE seq_min IS NOT $p0 OR seq_max IS NOT $p1
              OR ($p2 IS NOT NULL AND (observed_time_min IS NULL OR observed_time_min > $p2))
              OR ($p3 IS NOT NULL AND (observed_time_max IS NULL OR observed_time_max < $p3))
            """, bounds.Min, bounds.Max, bounds.ObsMin, bounds.ObsMax, cmd.Transaction == null ? 1 : 0);
        return bounds;
    }

    private string CreateSegment(SegmentFileName file, long now, string? predecessor, long lastSeq)
    {
        var path = PathFor(file);
        var temp = path + ".init";
        // No writer opens an unpublished file. An interrupted staging transaction can be rebuilt
        // entirely from the immutable predecessor, including progress and globally allocated seqs.
        DeleteStaging(temp);
        Store.CreateDatabaseFile(temp);
        using (var db = SegmentDb.Open(temp, writable: true))
        {
            using var cmd = db.CreateCommand();
            if (predecessor != null) cmd.Execute("ATTACH DATABASE $p0 AS old", new Uri(predecessor).AbsoluteUri + "?immutable=1");
            Commit(db, write =>
            {
                SegmentSchema.Create(write, schema);
                write.Execute("""
                    INSERT INTO _segment(singleton,contract_version,category,stream_id,source,segment_no,revision,schema_hash,
                      platform,hardware_uuid,machine_guid,created_at) VALUES(1,$p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10)
                    """, SegmentContract.Version, schema.Category, StreamId, schema.Source, file.SegmentNo,
                    file.Revision, schemaHash, binding.Platform, binding.HardwareUuid, binding.MachineGuid, now);
                if (predecessor != null) Carry(write, predecessor, lastSeq);
            });
            if (predecessor != null) cmd.Execute("DETACH DATABASE old");
            cmd.Execute("PRAGMA journal_mode=WAL");
        }
        File.Move(temp, path);
        return path;
    }

    private void Carry(SqliteCommand cmd, string predecessor, long lastSeq)
    {
        cmd.Execute("INSERT INTO _progress SELECT * FROM old._progress");
        cmd.Execute("INSERT INTO _runs SELECT * FROM old._runs WHERE stopped_at IS NULL");
        using var db = SegmentDb.Open(predecessor, immutable: true);
        var channels = new ChannelHistory();
        channels.Append(db);
        var predecessorMax = lastSeq;
        var referencedRuns = new HashSet<long>();
        using (var active = db.CreateCommand())
        {
            active.CommandText = "SELECT run FROM _runs WHERE stopped_at IS NULL";
            using var rows = active.ExecuteReader();
            while (rows.Read()) referencedRuns.Add(rows.GetInt64(0));
        }

        var stateCarries = new List<(string Kind, string Key, long Run, long At, Dictionary<string, object?> Values, List<string> Unknown,
            List<string> Cleared, Dictionary<string, FieldObservation> Confirmations)>();
        var oldKinds = SegmentSchema.Read(db, schema.Category, schema.Source).Kinds;
        foreach (var old in oldKinds.Where(k => k.Carry))
        {
            if (!kinds.TryGetValue(old.Name, out var kind) || !kind.Carry ||
                kind.CompatibleFieldsFrom(old) is not { } compatible) continue;
            Dictionary<string, SegmentState> states;
            if (cachedPath == predecessor && cachedSeq == predecessorMax && live.TryGetValue(old.Name, out var cached))
            {
                states = cached;
                StatePatch.RefreshConfirmations(db, old, states);
            }
            else
            {
                states = [];
                StatePatch.Replay(db, old, states);
            }
            var oldFieldsByName = old.Fields.ToDictionary(f => f.Name);
            var fieldsByName = kind.Fields.ToDictionary(f => f.Name);
            foreach (var (key, state) in states)
            {
                if (!shouldCarry(kind.Name, key, state.Values)) continue;
                // Two responses can arrive in the same millisecond. Preserve each originating sparse row separately.
                var surviving = new List<(string Name, FieldProvenance Prov)>();
                foreach (var (name, prov) in state.Provenance)
                {
                    if (!compatible.Contains(name)) continue;
                    var oldSpec = oldFieldsByName[name];
                    var spec = fieldsByName[name];
                    // Check invalidation under both the old schema's channel and the new schema's channel.
                    if (channels.Invalidates(prov, oldSpec.Channel) || channels.Invalidates(prov, spec.Channel)) continue;
                    if (state.Values.TryGetValue(name, out var val) && val == null && (!kind.HasCleared || spec.IsText)) continue;
                    surviving.Add((name, prov));
                }
                var emittedAny = false;
                foreach (var group in surviving.GroupBy(f => f.Prov.Seq).OrderBy(g => g.Key))
                {
                    var presentNames = group.Select(f => f.Name).ToHashSet();
                    // Drop any together group made incomplete by schema changes.
                    foreach (var tg in kind.Groups)
                        if (tg.Any(f => presentNames.Contains(f.Name)) && !tg.All(f => presentNames.Contains(f.Name)))
                            foreach (var f in tg) presentNames.Remove(f.Name);
                    if (presentNames.Count == 0) continue;

                    var values = new Dictionary<string, object?>();
                    var unknown = new List<string>();
                    var cleared = new List<string>();
                    foreach (var (name, _) in group)
                    {
                        if (!presentNames.Contains(name)) continue;
                        if (state.Unknown.Contains(name)) unknown.Add(name);
                        else if (state.Values.TryGetValue(name, out var val))
                        {
                            if (val == null) cleared.Add(name);
                            else values[name] = val;
                        }
                    }
                    if (values.Count == 0 && unknown.Count == 0 && cleared.Count == 0) continue;
                    var origin = group.First().Prov;
                    var confirmations = new Dictionary<string, FieldObservation>();
                    if (kind.Observation == ObservationKind.Sampled)
                    {
                        if (origin.RequestedAt is { } request && fieldsByName.ContainsKey(FieldObservation.RequestedAtColumn))
                            values[FieldObservation.RequestedAtColumn] = request;
                        foreach (var (name, prov) in group)
                        {
                            if (!presentNames.Contains(name) || prov.Confirmation is not { } confirmation) continue;
                            referencedRuns.Add(confirmation.Run);
                            confirmations.Add(name, confirmation);
                        }
                    }
                    referencedRuns.Add(origin.Run);
                    stateCarries.Add((kind.Name, key, origin.Run, origin.At, values, unknown, cleared, confirmations));
                    emittedAny = true;
                }
                // Preserve live objects even when all fields are empty or channel-invalidated, so subsequent
                // snapshots still detect disappearance without resurrecting stale field values.
                if (!emittedAny)
                {
                    referencedRuns.Add(state.Run);
                    stateCarries.Add((kind.Name, key, state.Run, state.At, [], [], [], []));
                }
            }
        }

        // Insert any stopped runs referenced by carried baselines so both FKs and channel histories remain intact.
        foreach (var run in referencedRuns.Order())
            cmd.Execute("INSERT OR IGNORE INTO _runs SELECT * FROM old._runs WHERE run=$p0", run);

        var baseline = schema.Kinds.Where(k => k.Shape == KindShape.State).ToDictionary(k => k.Name, _ => new Dictionary<string, SegmentState>());
        // Carry the latest available and latest mode rows independently per (run, channel) in original seq order.
        var channelCarries = new List<StreamChannel>();
        foreach (var ((run, _), list) in channels.Groups)
        {
            if (!referencedRuns.Contains(run)) continue;
            var lastAvail = list.LastOrDefault(c => c.Available.HasValue);
            var lastMode = list.LastOrDefault(c => c.Mode != null);
            if (lastAvail != null && lastMode != null && lastAvail.Seq == lastMode.Seq)
            {
                channelCarries.Add(lastAvail);
            }
            else
            {
                if (lastAvail != null) channelCarries.Add(lastAvail with { Mode = null });
                if (lastMode != null) channelCarries.Add(lastMode with
                {
                    Available = null,
                    Reason = lastMode.Available.HasValue ? null : lastMode.Reason
                });
            }
        }
        foreach (var c in channelCarries.OrderBy(c => c.Seq))
        {
            var round = new SegmentRound(cmd, kinds, c.Run, lastSeq, schema.Source, collectorIdentity, clock, baseline);
            lastSeq = round.WriteChannel(c.At, c.Name, c.Available, c.Mode, c.Reason);
            round.SaveBounds();
        }
        foreach (var item in stateCarries)
        {
            var round = new SegmentRound(cmd, kinds, item.Run, lastSeq, schema.Source, collectorIdentity, clock, baseline);
            lastSeq = round.WriteState(item.Kind, item.Key, "carry", item.At, null, item.Values, item.Unknown, item.Cleared);
            foreach (var (name, confirmation) in item.Confirmations)
                round.SaveConfirmation(lastSeq, name, confirmation, inherited: true);
            round.SaveBounds();
        }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(HostIdentity))]
internal sealed partial class SegmentJson : JsonSerializerContext;
