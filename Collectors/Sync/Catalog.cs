using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

internal sealed class Refusal(string code, string message, string? source = null) : IOException(message)
{
    internal Refusal(string message) : this("segment_refused", message) { }

    internal string Code { get; } = code;
    internal new string? Source { get; } = source;
}

internal static class Catalog
{
    internal static Entry[] Read(Store store, HostIdentity? host = null)
    {
        host ??= HostIdentity.Read();
        var entries = new List<Entry>();
        foreach (var (category, source, stream) in store.AllSegmentStreams())
        {
            foreach (var (path, file) in store.LatestSegments(category, source, stream))
            {
                // One unreadable or symlinked segment is not offered; it does not hold back healthy streams.
                try
                {
                    CheckPath(store, path);
                    entries.Add(ReadFile(store, path, category, source, stream, file, host));
                }
                catch (MigrationRequiredException) { throw; }
                catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException) { }
            }
        }
        return [.. entries];
    }

    internal static void CheckPath(Store store, string path)
    {
        for (var current = path; current != store.Root; current = Path.GetDirectoryName(current)!)
            if (current == null || new FileInfo(current).LinkTarget != null)
                throw new Refusal($"Linked segment path: {path}");
    }

    internal static Entry ReadFile(Store store, string path, string category, string source, string stream, SegmentFileName file, HostIdentity host)
    {
        using var db = DatabaseSnapshot.Open(path, SqliteOpenMode.ReadOnly);
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        var entry = ReadHeader(cmd, category, source, stream, file);
        var sealedFile = entry.Sealed && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly) &&
            cmd.Scalar("PRAGMA journal_mode") is "delete";
        return entry with
        {
            Size = new FileInfo(path).Length, Sealed = sealedFile,
            Sha256 = sealedFile ? SegmentReplacement.Digest(path) : null,
            RequireSubscription = category == "facts" && source == "android" &&
                entry.Identity.Platform == "android" && entry.Identity.WithLocalPointer(store, category, source, stream).IsThisHost(host)
        };
    }

    internal static Entry ReadHeader(SqliteCommand cmd, string category, string source, string stream, SegmentFileName file,
        bool includeMaxTime = true)
    {
        SegmentContract.Check(cmd.Connection!, cmd.Connection!.DataSource, transaction: cmd.Transaction);
        cmd.CommandText = """
            SELECT category,source,stream_id,segment_no,revision,platform,hardware_uuid,machine_guid,sealed_at,
                coalesce(seq_max,0),write_version,
                (SELECT coalesce(max(run),0) FROM _runs),
                (SELECT max(max(coalesce(stopped_at,confirmed_until_at),coalesce(confirmed_until_at,stopped_at))) FROM _runs),
                CASE WHEN $includeMaxTime THEN (SELECT max(t) FROM (
                    SELECT event_time_max AS t UNION ALL SELECT observed_time_max UNION ALL SELECT sealed_at
                    UNION ALL SELECT CASE WHEN sealed_at IS NOT NULL THEN (SELECT max(observed_at) FROM _confirmed) END
                )) END
            FROM _segment
            """;
        // Only sealed offers need a full confirmation scan. Local progress checks revisit every segment in the stream.
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$includeMaxTime", includeMaxTime);
        using var r = cmd.ExecuteReader();
        if (!r.Read() || r.GetString(0) != category || r.GetString(1) != source || r.GetString(2) != stream ||
            r.GetInt64(3) != file.SegmentNo || r.GetInt64(4) != file.Revision)
            throw new Refusal("segment_refused", "Segment identity disagrees with path", source);
        var entry = new Entry(category, source, stream, file.SegmentNo, file.Revision, file.ToString()[7..14],
            r.GetString(5), r[6] as string, r[7] as string, new(r.GetInt64(11), r.GetInt64(9), r[12] as long?, r.GetInt64(10)),
            0, !r.IsDBNull(8), null, r[13] as long?);
        if (r.Read()) throw new Refusal("segment_refused", "Expected one segment identity", source);
        return entry;
    }

    // Sequence numbers run on from one segment to the next. A new segment can be empty.
    internal static long LastSeq(Store store, Entry entry)
    {
        foreach (var (path, file) in store.LatestSegments(entry.Category, entry.Source, entry.StreamId).Reverse())
        {
            if (file.SegmentNo > entry.SegmentNo) continue;
            using var db = DatabaseSnapshot.OpenStandalone(path);
            using var cmd = db.CreateCommand();
            if (ReadHeader(cmd, entry.Category, entry.Source, entry.StreamId, file, includeMaxTime: false).Progress.Seq is > 0 and var seq) return seq;
        }
        return 0;
    }

    internal static long FirstSeq(string path)
    {
        using var db = DatabaseSnapshot.Open(path, SqliteOpenMode.ReadOnly);
        using var cmd = db.CreateCommand();
        return cmd.Scalar("SELECT seq_min FROM _segment") as long? ?? 1;
    }

    internal static bool Want(Store store, HostIdentity host, SyncConfig config, Entry entry, long nowUtcMs)
    {
        if (entry.Category is not ("facts" or "statements" or "readings") || !Instance.IsName(entry.Source) ||
            entry.Category == "statements" && entry.Source != "statements" || !Store.IsStreamId(entry.StreamId) ||
            SegmentFileName.Parse(entry.Segment) is not { } file || !HostIdentity.IsKnownPlatform(entry.Platform) ||
            entry.Progress.WriteVersion < 0 || entry.Sealed && (entry.Sha256?.Length != 64 || !entry.Sha256.All(char.IsAsciiHexDigitLower)))
            throw new Refusal("segment_refused", "Invalid catalog entry", entry.Source);
        if (config.Sources is [] || entry.Identity.WithLocalPointer(store, entry.Category, entry.Source, entry.StreamId).IsThisHost(host))
            return false;
        if (entry.Category != "statements")
        {
            if (entry.Sealed && config.SinceDays is int days && entry.MaxTimeMs < nowUtcMs - days * 86_400_000L) return false;
            if (config.Sources is { } sources && !sources.Contains(entry.Source) &&
                !(entry.Category == "readings" && sources.Contains("readings"))) return false;
        }
        if (store.IsSegmentStreamPointedTo(entry.Category, entry.Source, entry.StreamId))
            throw new Refusal("current_stream", "Stream has a current pointer", entry.Source);
        var target = store.SegmentFile(entry.Category, entry.Source, entry.StreamId, file);
        CheckDestination(store, target);
        SegmentVersion? same = null;
        foreach (var (path, localFile) in store.LatestSegments(entry.Category, entry.Source, entry.StreamId))
        {
            CheckDestination(store, path);
            using var db = DatabaseSnapshot.OpenStandalone(path);
            using var cmd = db.CreateCommand();
            var local = ReadHeader(cmd, entry.Category, entry.Source, entry.StreamId, localFile, includeMaxTime: false);
            if (local.Identity.IsThisHost(host) || local.Identity != entry.Identity)
                throw new Refusal("segment_refused", "Different segment host identity", entry.Source);
            if (local.SegmentNo != entry.SegmentNo) continue;
            if (local.Month != entry.Month) throw new Refusal("segment_refused", "Inconsistent segment month", entry.Source);
            same = Version(local);
        }
        var result = SegmentReplacement.Compare(same, Version(entry), () => SegmentReplacement.Digest(target), () => entry.Sha256!);
        if (result.Action == ReplacementAction.Refuse)
            throw result.Reason switch
            {
                ReplacementRefusal.AlreadySealed => new Refusal("segment_refused", "Local segment is already sealed", entry.Source),
                ReplacementRefusal.SealedDigestMismatch => new Refusal("sealed_digest_mismatch", "Sealed segment digest mismatch", entry.Source),
                _ => new Refusal("older_revision", "Older revision", entry.Source)
            };
        if (result.Action == ReplacementAction.Skip && entry.Sealed && !new FileInfo(target).IsReadOnly)
            Store.SetReadOnly(target, true);
        return result.Action == ReplacementAction.Install;

        static SegmentVersion Version(Entry e) => new(e.Revision, e.Sealed, e.Progress.Seq, e.Progress.WriteVersion);
    }

    internal static void CheckDestination(Store store, string path)
    {
        CheckPath(store, path);
        try { DatabaseSnapshot.CheckDestination(path); }
        catch (IOException error) { throw new Refusal(error.Message); }
    }
}
