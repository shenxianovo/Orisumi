using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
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

internal sealed class PageTransfer(Instance instance, HostIdentity host, Wire wire, Session session,
    long bytesPerSecond, CancellationToken stop)
{
    private static SyncJson Json => SyncJson.Default;
    private Store Store => instance.Store;
    private const int BatchSize = 4096;

    internal void Offer(string direction)
    {
        var entries = Catalog.Read(Store);
        wire.Send(Tag.Catalog, entries, Json.EntryArray);
        var offered = entries.ToDictionary(e => (e.Source, e.DatabaseId));
        while (true)
        {
            var tag = wire.ReadHeader(out var length);
            if (tag == Tag.CatalogEnd)
            {
                wire.ReadSignal(length);
                return;
            }
            if (tag != Tag.Request) throw new InvalidDataException("Expected a database request");
            var request = wire.Json(length, Json.Request);
            if (!offered.Remove((request.Source, request.DatabaseId), out var entry))
                throw new InvalidDataException("Database was not offered");
            var transfer = new Transfer(direction, entry);
            try { Send(entry, request, transfer); }
            catch (Exception error)
            {
                transfer.Reason = error.Message;
                session.Transfers.Add(transfer);
                throw;
            }
        }
    }

    private void Send(Entry entry, Request request, Transfer transfer)
    {
        using var snapshot = new Snapshot(Store.Database(entry.Source, entry.DatabaseId), entry);
        transfer.SizeBytes = snapshot.Size;
        transfer.Progress = snapshot.Progress;
        wire.Send(Tag.Metadata, new Metadata(snapshot.Size, snapshot.PageSize, snapshot.Hash, snapshot.Progress), Json.Metadata);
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
        var limiter = new RateLimiter(bytesPerSecond);
        long previous = -1;
        while (true)
        {
            var tag = wire.ReadHeader(out var length);
            if (tag == Tag.Stored)
            {
                wire.ReadSignal(length);
                return;
            }
            if (tag == Tag.Rejected)
            {
                transfer.Reason = wire.Json(length, Json.Fault).Message;
                session.Transfers.Add(transfer);
                return;
            }
            if (tag != Tag.Pages) throw new InvalidDataException("Expected page request");
            foreach (var index in wire.Json(length, Json.Int64Array))
            {
                if (index <= previous || index >= snapshot.Size / snapshot.PageSize) throw new InvalidDataException("Invalid page index");
                previous = index;
                wire.WritePage(snapshot.PageAt(index), limiter, transfer, stop);
                transfer.Pages++;
            }
        }
    }

    internal void Fetch(string direction)
    {
        var entries = wire.Receive(Tag.Catalog, Json.EntryArray);
        foreach (var entry in entries)
        {
            var transfer = new Transfer(direction, entry);
            try
            {
                if (!Catalog.Want(Store, host, entry)) continue;
                Receive(entry, transfer);
            }
            catch (Refusal error)
            {
                transfer.Outcome = "refused";
                transfer.Reason = error.Message;
            }
            catch (Exception error)
            {
                transfer.Reason = error.Message;
                session.Transfers.Add(transfer);
                throw;
            }
            session.Transfers.Add(transfer);
        }
        wire.Signal(Tag.CatalogEnd);
    }

    private void Receive(Entry entry, Transfer transfer)
    {
        var target = Store.Database(entry.Source, entry.DatabaseId);
        var partial = target + ".partial";
        Directory.CreateDirectory(Store.Observations(entry.Source));
        var exists = File.Exists(target);
        try
        {
            DatabaseSnapshot.DeletePartial(partial);
            // A copy keeps its source's mode; a new one gets the mode of a database this host creates.
            if (exists) File.Copy(target, partial);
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
                wire.Send(Tag.Request, new Request(entry.Source, entry.DatabaseId, blocks.ToArray()), Json.Request);
                meta = wire.Receive(Tag.Metadata, Json.Metadata);
                if (!Snapshot.ValidSize(meta.Size, meta.PageSize)) throw new InvalidDataException("Invalid snapshot dimensions");
                transfer.SizeBytes = meta.Size;
                transfer.Progress = meta.Progress;
                var pages = ChangedPages(file, buffer, meta);
                foreach (var batch in pages.Chunk(BatchSize))
                {
                    wire.Send(Tag.Pages, batch, Json.Int64Array);
                    foreach (var index in batch)
                    {
                        var page = buffer.AsSpan(0, meta.PageSize);
                        wire.ReceivePage(page, transfer);
                        var offset = index * meta.PageSize;
                        if (offset > file.Length) throw new InvalidDataException("Missing preceding snapshot pages");
                        file.Position = offset;
                        file.Write(page);
                        transfer.Pages++;
                    }
                }
                if (meta.Size > file.Length) throw new InvalidDataException("Missing snapshot pages");
                file.SetLength(meta.Size);
                file.Position = 0;
                if (Convert.ToHexStringLower(SHA256.HashData(file)) != meta.Sha256)
                    throw new InvalidDataException("Snapshot SHA-256 mismatch");
                file.Position = 18;
                if (file.ReadByte() != 1 || file.ReadByte() != 1) throw new InvalidDataException("Expected rollback journal format");
            }
            using (var copy = DatabaseSnapshot.Open(partial, SqliteOpenMode.ReadOnly))
            using (var cmd = copy.CreateCommand())
            {
                if (cmd.Scalar("PRAGMA integrity_check") is not "ok" || (long)cmd.Scalar("PRAGMA page_size")! != meta.PageSize ||
                    DatabaseHost.Read(copy) != entry.Identity ||
                    Catalog.ReadProgress(copy) != meta.Progress) throw new InvalidDataException("Snapshot verification failed");
            }
            // The session lock still covers the second check and rename.
            try
            {
                if (!Catalog.Want(Store, host, entry with { Progress = meta.Progress }))
                    throw new Refusal("Snapshot revision already present");
            }
            catch (Refusal error)
            {
                wire.Send(Tag.Rejected, new Fault("refused", error.Message), Json.Fault);
                throw;
            }
            try { AtomicFile.Replace(partial, target); }
            catch (IOException error)
            {
                // A reader on Windows can hold the target without sharing delete. The old copy stays; the next
                // session retries, and the rest of this one goes on.
                transfer.Reason = error.Message;
                wire.Send(Tag.Rejected, new Fault("failed", error.Message), Json.Fault);
                return;
            }
            transfer.Outcome = exists ? "replaced" : "created";
            wire.Signal(Tag.Stored);
        }
        finally { DatabaseSnapshot.DeletePartial(partial); }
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
