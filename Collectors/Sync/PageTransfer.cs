using System.Diagnostics;
using System.Security.Cryptography;
using Orisumi.Capture.Segments;
using ZstdSharp;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

internal sealed class RateLimiter(long bytesPerSecond)
{
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private double next;
    internal int ChunkSize { get; } = (int)Math.Min(bytesPerSecond, Snapshot.BlockSize);

    // Windows sleeps in ~15.6 ms ticks, so waiting after every 4 KiB page at 2 MB/s (2 ms each) ran at 260 KB/s.
    // Sleep only once the debt is worth a tick, and keep a little credit so an oversleep is made up afterwards.
    private const double MinimumSleep = 0.02, Credit = 0.1;

    internal void Wait(int bytes, CancellationToken stop)
    {
        var now = elapsed.Elapsed.TotalSeconds;
        next = Math.Max(next, now - Credit) + (double)bytes / bytesPerSecond;
        var delay = next - now;
        if (delay >= MinimumSleep && stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(delay))) stop.ThrowIfCancellationRequested();
    }
}

internal sealed class TransferError(Fault fault, Exception inner) : IOException(fault.Message, inner)
{
    internal Fault Fault { get; } = fault;
}

internal sealed class PageTransfer(Instance instance, HostIdentity host, Wire wire, Session session,
    SyncConfig config, CancellationToken stop)
{
    private static SyncJson Json => SyncJson.Default;
    private Store Store => instance.Store;
    private const int BatchSize = 4096;
    internal Fault? FirstRefusal { get; private set; }

    private void Reject(Transfer transfer, Fault fault)
    {
        transfer.Reject(fault);
        if (fault.Outcome == "refused") FirstRefusal ??= fault with { Source = transfer.Source };
    }

    private void Abort(Transfer transfer, Exception error)
    {
        var fault = Fault.From(error, transfer.Source);
        if (transfer.Outcome is not ("created" or "replaced" or "superseded"))
            transfer.Reject(fault);
        session.Transfers.Add(transfer);
        if (error is not PeerError) throw new TransferError(fault, error);
    }

    internal void Offer(string direction)
    {
        // Both roles complete the catalog exchange. Only listed entries can be requested.
        var entries = config.Share ? Catalog.Read(Store, host) : [];
        wire.Send(Tag.Catalog, entries, Json.EntryArray);
        var offered = entries.Index().ToDictionary(item => item.Index, item => item.Item);
        // Requests follow the order of the catalog, so what lies before one is done or not wanted.
        var total = Math.Max(1.0, entries.Sum(e => e.Size));
        Fault? offerRefusal = null;
        while (true)
        {
            var tag = wire.ReadHeader(out var length);
            if (tag == Tag.CatalogEnd)
            {
                var end = wire.Json(length, Json.CatalogEnd);
                if (end.Refused is { Outcome: not "refused" }) throw new InvalidDataException("Invalid catalog refusal");
                if (end.Refused is not null) offerRefusal = end.Refused;
                FirstRefusal ??= offerRefusal;
                session.Fraction = 1;
                session.SendingUntil = Environment.TickCount64;
                return;
            }
            if (tag != Tag.Request) throw new InvalidDataException("Expected a database request");
            var request = wire.Json(length, Json.Request);
            if (!offered.Remove(request.EntryIndex, out var entry))
                throw new InvalidDataException("Database was not offered");
            if (request.Have < 0) throw new InvalidDataException("Invalid sequence number in request");
            var transfer = new Transfer(direction, entry);
            var before = entries.Take(request.EntryIndex).Sum(e => e.Size);
            session.SendingFrom ??= Environment.TickCount64;
            try
            {
                Send(entry, request, transfer, part => session.Fraction = (before + part * entry.Size) / total);
                if (transfer.Outcome == "refused")
                    offerRefusal ??= new Fault("refused", transfer.ReasonCode ?? "segment_refused", transfer.Reason ?? "", transfer.Source);
            }
            catch (Exception error)
            {
                Abort(transfer, error);
                throw;
            }
        }
    }

    private void Send(Entry entry, Request request, Transfer transfer, Action<double> reached)
    {
        var name = SegmentFileName.Parse(entry.Segment)!.Value;
        var path = Store.SegmentFile(entry.Category, entry.Source, entry.StreamId, name);
        Catalog.CheckPath(Store, path);
        if (entry.Sealed)
        {
            var current = Catalog.ReadFile(Store, path, entry.Category, entry.Source, entry.StreamId, name, host);
            if (current != entry) throw new Refusal("Sealed segment changed");
            wire.Send(Tag.Metadata, new Metadata(entry.Size, 0, entry.Sha256!, true, entry.Progress), Json.Metadata);
            Begin(path, request, transfer);
            using var file = File.OpenRead(path);
            using var frames = new DataFrames(wire, transfer, config.BytesPerSecond, stop);
            using (var compressed = new CompressionStream(frames, 3, leaveOpen: true))
            {
                var buffer = new byte[Snapshot.BlockSize];
                int count;
                while ((count = file.Read(buffer)) > 0)
                {
                    compressed.Write(buffer, 0, count);
                    reached((double)file.Position / entry.Size);
                }
            }
            wire.Signal(Tag.DataEnd);
            Acknowledged(wire.ReadHeader(out var length), length, transfer);
            return;
        }
        using var snapshot = new Snapshot(path, entry);
        transfer.SizeBytes = snapshot.Size;
        transfer.Progress = snapshot.Progress;
        wire.Send(Tag.Metadata, new Metadata(snapshot.Size, snapshot.PageSize, snapshot.Hash, snapshot.Sealed, snapshot.Progress), Json.Metadata);
        Begin(path, request, transfer);
        for (long offset = 0; offset < snapshot.Size; offset += Snapshot.BlockSize)
        {
            stop.ThrowIfCancellationRequested();
            var block = snapshot.BlockAt(offset);
            var index = offset / Snapshot.BlockSize;
            if (index < request.Blocks.Length && Digest(block) == request.Blocks[index]) continue;
            var hashes = new string[block.Length / snapshot.PageSize];
            for (var p = 0; p < hashes.Length; p++) hashes[p] = Digest(block.Slice(p * snapshot.PageSize, snapshot.PageSize));
            wire.Send(Tag.Block, new Block(offset, hashes), Json.Block);
        }
        wire.Signal(Tag.HashesEnd);
        var limiter = new RateLimiter(config.BytesPerSecond);
        long previous = -1;
        while (true)
        {
            var tag = wire.ReadHeader(out var length);
            if (tag is Tag.Stored or Tag.Rejected)
            {
                Acknowledged(tag, length, transfer);
                return;
            }
            if (tag != Tag.Pages) throw new InvalidDataException("Expected page request");
            foreach (var index in wire.Json(length, Json.Int64Array))
            {
                if (index <= previous || index >= snapshot.Size / snapshot.PageSize) throw new InvalidDataException("Invalid page index");
                previous = index;
                wire.WritePage(snapshot.PageAt(index), limiter, transfer, stop);
                transfer.Pages++;
                reached((double)(index + 1) * snapshot.PageSize / snapshot.Size);
            }
        }
    }

    // The stage changes only once the records are counted, so that nobody is shown a zero before.
    private void Begin(string path, Request request, Transfer transfer)
    {
        // The log of the rounds themselves grows with every one of them. It is no news to whoever started this one.
        // The receiver may have left out earlier segments. Their records do not travel with this one.
        if (IsNews(transfer.Source))
            session.Sending = session.Sent + Math.Max(0, transfer.Progress!.Seq - Math.Max(request.Have, Catalog.FirstSeq(path) - 1));
        session.Stage = SyncStage.Sending;
    }

    private static bool IsNews(string source) => source != SyncEngine.Collector.Source;

    private void Acknowledged(Tag tag, int length, Transfer transfer)
    {
        if (tag == Tag.Stored)
        {
            wire.ReadSignal(length);
            session.Sent = session.Sending;
            return;
        }
        if (tag != Tag.Rejected) throw new InvalidDataException("Expected transfer acknowledgement");
        session.Sending = session.Sent;
        var fault = wire.Json(length, Json.Fault);
        if (fault.Outcome is not ("refused" or "failed")) throw new InvalidDataException("Invalid transfer outcome");
        transfer.Reject(fault);
        session.Transfers.Add(transfer);
    }

    private bool Want(Entry entry) => Catalog.Want(Store, host, config, entry, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    internal void Fetch(string direction)
    {
        var entries = wire.Receive(Tag.Catalog, Json.EntryArray);
        Fault? refused = null;
        foreach (var (index, entry) in entries.Index())
        {
            var transfer = new Transfer(direction, entry);
            try
            {
                if (!Want(entry))
                {
                    if (entry.RequireSubscription && entry.Category == "facts" &&
                        config.Sources is { } sources && !sources.Contains(entry.Source))
                    {
                        var fault = new Fault("refused", "source_not_subscribed", $"Not subscribed to {entry.Source}", entry.Source);
                        Reject(transfer, fault);
                        refused ??= fault;
                        session.Transfers.Add(transfer);
                    }
                    continue;
                }
                Receive(index, entry, transfer);
                if (transfer.Outcome == "refused")
                    refused ??= new Fault("refused", transfer.ReasonCode ?? "segment_refused", transfer.Reason ?? "", transfer.Source);
            }
            catch (Refusal error)
            {
                var fault = Fault.From(error, entry.Source);
                Reject(transfer, fault);
                refused ??= fault;
            }
            catch (Exception error)
            {
                Abort(transfer, error);
                throw;
            }
            session.Transfers.Add(transfer);
        }
        wire.Send(Tag.CatalogEnd, new CatalogEnd(refused), Json.CatalogEnd);
    }

    private void Receive(int index, Entry entry, Transfer transfer)
    {
        var name = SegmentFileName.Parse(entry.Segment)!.Value;
        var target = Store.SegmentFile(entry.Category, entry.Source, entry.StreamId, name);
        var partial = target + ".partial";
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var exists = File.Exists(target);
        try
        {
            DatabaseSnapshot.DeletePartial(partial);
            // A copy keeps its source's mode; a new one gets the mode of a database this host creates.
            if (exists && !entry.Sealed)
            {
                File.Copy(target, partial);
                Store.SetReadOnly(partial, false);
            }
            else Store.CreateDatabaseFile(partial);
            Metadata meta;
            using (var file = new FileStream(partial, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var buffer = new byte[Snapshot.BlockSize];
                var blocks = new List<string>();
                while (file.Position < file.Length)
                {
                    var count = (int)Math.Min(buffer.Length, file.Length - file.Position);
                    file.ReadExactly(buffer.AsSpan(0, count));
                    blocks.Add(Digest(buffer.AsSpan(0, count)));
                }
                wire.Send(Tag.Request, new Request(index, blocks.ToArray(), Catalog.LastSeq(Store, entry)), Json.Request);
                meta = wire.Receive(Tag.Metadata, Json.Metadata);
                transfer.SizeBytes = meta.Size;
                transfer.Progress = meta.Progress;
                if (entry.Sealed)
                {
                    if (!meta.Sealed || meta.PageSize != 0 || meta.Size != entry.Size || meta.Size <= 0 ||
                        meta.Sha256 != entry.Sha256 || meta.Progress != entry.Progress)
                        throw new InvalidDataException("Sealed metadata disagrees with catalog");
                    using var frames = new DataFrames(wire, transfer, config.BytesPerSecond, stop);
                    using var decompressed = new DecompressionStream(frames, leaveOpen: true);
                    int count;
                    while ((count = decompressed.Read(buffer)) > 0)
                    {
                        if (count > meta.Size - file.Length) throw new InvalidDataException("Decompressed segment too large");
                        file.Write(buffer, 0, count);
                    }
                    if (!frames.Ended || file.Length != meta.Size) throw new InvalidDataException("Incomplete sealed segment");
                }
                else
                {
                    if (!Snapshot.ValidSize(meta.Size, meta.PageSize)) throw new InvalidDataException("Invalid snapshot dimensions");
                    var pages = ChangedPages(file, buffer, meta);
                    foreach (var batch in pages.Chunk(BatchSize))
                    {
                        wire.Send(Tag.Pages, batch, Json.Int64Array);
                        foreach (var pageIndex in batch)
                        {
                            var page = buffer.AsSpan(0, meta.PageSize);
                            wire.ReceivePage(page, transfer);
                            var offset = pageIndex * meta.PageSize;
                            if (offset > file.Length) throw new InvalidDataException("Missing preceding snapshot pages");
                            file.Position = offset;
                            file.Write(page);
                            transfer.Pages++;
                        }
                    }
                    if (meta.Size > file.Length) throw new InvalidDataException("Missing snapshot pages");
                    file.SetLength(meta.Size);
                }
                file.Position = 0;
                if (Convert.ToHexStringLower(SHA256.HashData(file)) != meta.Sha256)
                    throw new InvalidDataException("Snapshot SHA-256 mismatch");
                file.Position = 18;
                if (file.ReadByte() != 1 || file.ReadByte() != 1) throw new InvalidDataException("Expected rollback journal format");
            }
            var check = SegmentChecker.Check(partial);
            if (!check.Valid) throw new InvalidDataException(string.Join("; ", check.Errors));
            try
            {
                using (var copy = DatabaseSnapshot.OpenStandalone(partial))
                using (var cmd = copy.CreateCommand())
                {
                    var header = Catalog.ReadHeader(cmd, entry.Category, entry.Source, entry.StreamId, name);
                    if (header.Identity != entry.Identity || header.Progress != meta.Progress || header.Sealed != meta.Sealed ||
                        !entry.Sealed && (long)cmd.Scalar("PRAGMA page_size")! != meta.PageSize)
                        throw new InvalidDataException("Snapshot verification failed");
                    if (!Want(header with { Size = meta.Size, Sha256 = meta.Sha256 }))
                        throw new Refusal("Snapshot revision already present");
                }
                transfer.Outcome = Install(entry, name, target, partial, meta.Sealed);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                var fault = Fault.From(error, entry.Source);
                Reject(transfer, fault);
                wire.Send(Tag.Rejected, fault, Json.Fault);
                return;
            }
            wire.Signal(Tag.Stored);
        }
        finally
        {
            try { DatabaseSnapshot.DeletePartial(partial); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private string Install(Entry entry, SegmentFileName name, string target, string partial, bool sealedFile)
    {
        var older = Store.Segments(entry.Category, entry.Source, entry.StreamId)
            .Where(s => s.File.SegmentNo == name.SegmentNo && s.File.Revision < name.Revision).ToArray();
        var archivedCopies = new List<(string Old, string Archive)>();
        var exists = File.Exists(target);
        var restore = exists && OperatingSystem.IsWindows() && new FileInfo(target).IsReadOnly;
        var installed = false;
        try
        {
            // Keep older revisions readable in place until the new revision is installed, so readers never see a gap.
            foreach (var (old, file) in older)
            {
                // Superseded revisions are omitted from catalog comparisons but still moved here.
                Catalog.CheckDestination(Store, old);
                var archive = UniqueArchivePath(Store.SupersededSegmentFile(entry.Category, entry.Source, entry.StreamId, file));
                Catalog.CheckPath(Store, archive);
                Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
                File.Copy(old, archive);
                if (new FileInfo(old).IsReadOnly) Store.SetReadOnly(archive, true);
                archivedCopies.Add((old, archive));
            }
            if (restore) Store.SetReadOnly(target, false);
            if (sealedFile && !OperatingSystem.IsWindows()) Store.SetReadOnly(partial, true);
            AtomicFile.Replace(partial, target);
            installed = true;
            if (sealedFile && OperatingSystem.IsWindows()) Store.SetReadOnly(target, true);
        }
        catch
        {
            if (!installed)
            {
                if (restore) Store.SetReadOnly(target, true);
                foreach (var (_, archive) in archivedCopies)
                {
                    try
                    {
                        if (File.Exists(archive)) Store.SetReadOnly(archive, false);
                        File.Delete(archive);
                    }
                    catch { }
                }
            }
            throw;
        }
        foreach (var (old, _) in archivedCopies)
        {
            try
            {
                if (OperatingSystem.IsWindows() && new FileInfo(old).IsReadOnly) Store.SetReadOnly(old, false);
                File.Delete(old);
            }
            catch { /* New higher revision is already authoritative via LatestSegments. */ }
        }
        return archivedCopies.Count > 0 ? "superseded" : exists ? "replaced" : "created";
    }

    private static string UniqueArchivePath(string path)
    {
        if (!File.Exists(path)) return path;
        for (var i = 1; ; i++)
        {
            var candidate = $"{path}.{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.{i}";
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private List<long> ChangedPages(FileStream file, byte[] buffer, Metadata meta)
    {
        var pages = new List<long>();
        long previous = -1;
        while (true)
        {
            var tag = wire.ReadHeader(out var length);
            if (tag == Tag.HashesEnd)
            {
                wire.ReadSignal(length);
                return pages;
            }
            if (tag != Tag.Block) throw new InvalidDataException("Expected block hashes");
            var block = wire.Json(length, Json.Block);
            if (block.Offset <= previous || block.Offset % Snapshot.BlockSize != 0 || block.Offset >= meta.Size ||
                block.Hashes.Length != Math.Min(Snapshot.BlockSize, meta.Size - block.Offset) / meta.PageSize)
                throw new InvalidDataException("Invalid block range");
            previous = block.Offset;
            var available = (int)Math.Clamp(file.Length - block.Offset, 0, Snapshot.BlockSize);
            file.Position = block.Offset;
            file.ReadExactly(buffer.AsSpan(0, available));
            for (var p = 0; p < block.Hashes.Length; p++)
            {
                var start = p * meta.PageSize;
                if (start + meta.PageSize > available || Digest(buffer.AsSpan(start, meta.PageSize)) != block.Hashes[p])
                    pages.Add(block.Offset / meta.PageSize + p);
            }
        }
    }

    private static string Digest(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }
}
