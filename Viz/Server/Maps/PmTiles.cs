using System.Buffers.Binary;
using System.IO.Compression;

namespace Orisumi.Viz;

internal sealed class PmTiles(MapDownload download)
{
    private const int Chunk = 1 << 20;
    private readonly Dictionary<long, Task<byte[]>> chunks = [];
    private readonly Dictionary<long, Task<Entry[]>> leaves = [];
    private Uri? url;
    private Entry[] root = [];
    private long leafBase, tileBase;
    private byte directoryCompression, tileCompression;

    internal struct Entry
    {
        internal long Id, Offset;
        internal int Run, Length;
    }

    internal static long Id(Tile tile)
    {
        var (z, x, y) = tile;
        long id = ((1L << (2 * z)) - 1) / 3;
        for (int s = (1 << z) >> 1; s > 0; s >>= 1)
        {
            int rx = x & s, ry = y & s;
            id += (long)((3 * rx) ^ ry) * s;
            if (ry == 0)
                (x, y) = rx == 0 ? (y, x) : (s - 1 - y, s - 1 - x);
        }
        return id;
    }

    internal static Entry[] Decode(ReadOnlySpan<byte> bytes)
    {
        var entries = new Entry[Varint.Read(ref bytes)];
        long id = 0, next = 0;
        foreach (ref var entry in entries.AsSpan()) entry.Id = id += Varint.Read(ref bytes);
        foreach (ref var entry in entries.AsSpan()) entry.Run = (int)Varint.Read(ref bytes);
        foreach (ref var entry in entries.AsSpan()) entry.Length = (int)Varint.Read(ref bytes);
        foreach (ref var entry in entries.AsSpan())
        {
            long offset = Varint.Read(ref bytes);
            entry.Offset = offset == 0 ? next : offset - 1;
            next = entry.Offset + entry.Length;
        }
        return entries;
    }

    internal static Entry? Find(Entry[] entries, long id)
    {
        int lo = 0, hi = entries.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (entries[mid].Id <= id) lo = mid + 1;
            else hi = mid;
        }
        if (lo == 0) return null;
        var e = entries[lo - 1];
        return e.Run == 0 || id - e.Id < e.Run ? e : null;
    }

    private async Task Open(CancellationToken stop)
    {
        var today = DateTime.UtcNow.Date;
        for (int day = 1; day <= 10; day++)
        {
            url = new(FormattableString.Invariant($"https://build.protomaps.com/{today.AddDays(-day):yyyyMMdd}.pmtiles"));
            if (await download.Get(url, stop, 0, Chunk) is not { Data: var header }) continue;
            if (!header.AsSpan().StartsWith("PMTiles\x03"u8) || header[99] != 1)
                throw new InvalidDataException("矢量地图格式不符。");
            long At(int offset) => BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(offset));
            leafBase = At(40);
            tileBase = At(56);
            directoryCompression = header[97];
            tileCompression = header[98];
            chunks[0] = Task.FromResult(header);
            root = Decode(await Blob(At(8), (int)At(16), directoryCompression, stop));
            return;
        }
        throw new IOException("近十天没有可用的矢量地图。");
    }

    private async Task<byte[]> Blob(long offset, int length, byte compression, CancellationToken stop)
    {
        var bytes = new byte[length];
        int copied = 0;
        while (copied < length)
        {
            long start = offset / Chunk * Chunk;
            Task<byte[]> task;
            lock (chunks)
            {
                if (!chunks.TryGetValue(start, out task!)) chunks[start] = task = Fetch(start);
            }
            var block = await task;
            int skip = (int)(offset - start);
            int n = Math.Min(length - copied, block.Length - skip);
            if (n <= 0) throw new InvalidDataException("矢量瓦片越界。");
            Buffer.BlockCopy(block, skip, bytes, copied, n);
            offset += n;
            copied += n;
        }
        if (compression == 1) return bytes;
        if (compression != 2) throw new InvalidDataException("矢量地图压缩格式不符。");
        using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();

        async Task<byte[]> Fetch(long start) =>
            (await download.Get(url!, stop, start, Chunk) ?? throw new IOException("找不到矢量地图分段。")).Data;
    }

    private async Task<Entry[]> Leaf(Entry e, CancellationToken stop) =>
        Decode(await Blob(leafBase + e.Offset, e.Length, directoryCompression, stop));

    private async Task<byte[]> Read(Tile tile, CancellationToken stop)
    {
        long id = Id(tile);
        var index = root;
        while (Find(index, id) is { } e)
        {
            if (e.Run > 0) return await Blob(tileBase + e.Offset, e.Length, tileCompression, stop);
            Task<Entry[]> task;
            lock (leaves)
            {
                if (!leaves.TryGetValue(e.Offset, out task!)) leaves[e.Offset] = task = Leaf(e, stop);
            }
            index = await task;
        }
        return [];
    }

    internal async Task Fetch(IEnumerable<Tile> tiles, string directory, CancellationToken stop)
    {
        string PathOf(Tile t) => Path.Combine(directory, "v", t.Name);
        var missing = tiles.Where(t => !File.Exists(PathOf(t))).OrderBy(Id).ToArray();
        if (missing.Length == 0) return;
        if (url == null) await Open(stop);
        await Parallel.ForEachAsync(missing, MapDownload.Parallelism(stop), async (tile, token) =>
        {
            var bytes = await Read(tile, token);
            MapDownload.Save(PathOf(tile), stream => stream.Write(bytes));
        });
        chunks.Clear();
        leaves.Clear();
    }
}

internal static class Varint
{
    internal static long Read(ref ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            byte b = bytes[0];
            bytes = bytes[1..];
            value |= (long)(b & 127) << shift;
            if (b < 128) return value;
        }
        throw new InvalidDataException("地图整数编码无效。");
    }
}
