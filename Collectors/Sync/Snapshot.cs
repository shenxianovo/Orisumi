using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using SQLitePCL;

namespace Orisumi.Collectors.Sync;

// The memory database owns the contiguous buffer. NOCOPY borrows it until the connection closes.
internal sealed unsafe class Snapshot : IDisposable
{
    internal const int BlockSize = 65536;
    private readonly SqliteConnection memory;
    private readonly IntPtr buffer;
    internal long Size { get; }
    internal int PageSize { get; }
    internal bool Sealed { get; }
    internal Progress Progress { get; }
    internal string Hash { get; }

    internal Snapshot(string path, Entry entry)
    {
        memory = DatabaseSnapshot.Open(":memory:", SqliteOpenMode.ReadWriteCreate);
        try
        {
            using var source = DatabaseSnapshot.Open(path, SqliteOpenMode.ReadOnly);
            using var tx = source.BeginTransaction(deferred: true);
            using var cmd = source.CreateCommand();
            cmd.Transaction = tx;
            var pageSize = (long)cmd.Scalar("PRAGMA page_size")!;
            var capacity = checked(pageSize * (long)cmd.Scalar("PRAGMA page_count")!);
            var storage = raw.sqlite3_malloc64(capacity);
            if (storage == IntPtr.Zero) throw new OutOfMemoryException();
            // FREEONCLOSE transfers ownership (SQLite also frees it on failure). The read transaction
            // pins page_count across backup, so the destination never needs a second growing buffer.
            if (raw.sqlite3_deserialize(memory.Handle!, "main", storage, 0, capacity, 1) != raw.SQLITE_OK)
                throw new IOException("Could not initialize the SQLite snapshot buffer");
            using var settings = memory.CreateCommand();
            settings.Execute($"PRAGMA page_size={pageSize}");
            source.BackupDatabase(memory);
            buffer = raw.sqlite3_serialize(memory.Handle!, "main", out var size, 1);
            if (buffer == IntPtr.Zero || size != capacity || size < 100)
                throw new InvalidDataException("SQLite did not return the complete snapshot");
            Size = size;
            var header = new Span<byte>((void*)buffer, 100);
            var encoded = BinaryPrimitives.ReadUInt16BigEndian(header[16..]);
            PageSize = encoded == 1 ? BlockSize : encoded;
            if (!ValidSize(Size, PageSize)) throw new InvalidDataException("Invalid SQLite page size");
            header[18] = header[19] = 1;
            // Backup may leave WAL-mode page 1 cached on its connection. A fresh read-only
            // pager reads the normalized header and exactly the bytes the peer will receive.
            using var view = DatabaseSnapshot.Open(":memory:", SqliteOpenMode.ReadWriteCreate);
            if (raw.sqlite3_deserialize(view.Handle!, "main", buffer, size, size, 4) != raw.SQLITE_OK)
                throw new IOException("Could not open the serialized snapshot");
            using var command = view.CreateCommand();
            var metadata = Catalog.ReadHeader(command, entry.Category, entry.Source, entry.StreamId,
                Orisumi.Core.SegmentFileName.Parse(entry.Segment)!.Value);
            if (metadata.Identity != entry.Identity) throw new Refusal("Snapshot identity changed");
            Progress = metadata.Progress;
            Sealed = metadata.Sealed;
            // A backup may normalize page 1. A concurrently sealed segment must retain the
            // author's canonical bytes so its next sealed offer has the same digest.
            if (Sealed)
            {
                using var canonical = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (canonical.Length != Size) throw new IOException("Sealed segment changed size during snapshot");
                for (long offset = 0; offset < Size; offset += BlockSize)
                    canonical.ReadExactly(new Span<byte>((byte*)buffer + offset, (int)Math.Min(BlockSize, Size - offset)));
                if (header[18] != 1 || header[19] != 1) throw new IOException("Segment sealing is in progress");
            }
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (long offset = 0; offset < Size; offset += BlockSize) digest.AppendData(BlockAt(offset));
            Hash = Convert.ToHexStringLower(digest.GetHashAndReset());
        }
        catch { memory.Dispose(); throw; }
    }

    internal static bool ValidSize(long size, int pageSize) =>
        pageSize is >= 512 and <= BlockSize && BlockSize % pageSize == 0 && size > 0 && size % pageSize == 0;

    internal ReadOnlySpan<byte> BlockAt(long offset) => Slice(offset, (int)Math.Min(BlockSize, Size - offset));
    internal ReadOnlySpan<byte> PageAt(long index) => Slice(checked(index * PageSize), PageSize);
    private ReadOnlySpan<byte> Slice(long offset, int length)
    {
        if (offset < 0 || length < 0 || offset > Size - length) throw new InvalidDataException("Invalid snapshot offset");
        return new((byte*)buffer + offset, length);
    }

    public void Dispose() => memory.Dispose();
}
