using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Orisumi.Collectors.Sync;

internal sealed class PeerError(Fault fault) : IOException(fault.Message)
{
    internal string Outcome => fault.Outcome;
}

// The big-endian length includes the one-byte message tag. Each state accepts only its own tags.
internal enum Tag : byte { Hello, Clock, Catalog, Request, Metadata, Block, HashesEnd, Pages, Data, Stored, CatalogEnd, End, Error, Rejected }

internal sealed class Wire(TcpClient client, Session session)
{
    private static readonly Signal Empty = new();
    private const int ControlLimit = 8 * 1024 * 1024;
    private readonly NetworkStream stream = client.GetStream();

    internal void Send<T>(Tag tag, T message, JsonTypeInfo<T> type) =>
        Write(tag, JsonSerializer.SerializeToUtf8Bytes(message, type));

    internal void Signal(Tag tag) => Send(tag, Empty, SyncJson.Default.Signal);

    internal void Write(Tag tag, ReadOnlySpan<byte> bytes)
    {
        Header(tag, bytes.Length);
        Payload(bytes);
    }

    internal void WritePage(ReadOnlySpan<byte> page, RateLimiter limiter, Transfer transfer, CancellationToken stop)
    {
        Header(Tag.Data, page.Length);
        while (!page.IsEmpty)
        {
            // A slow configured rate must still make progress within the peer's idle timeout.
            var count = Math.Min(page.Length, limiter.ChunkSize);
            limiter.Wait(count, stop);
            Payload(page[..count]);
            transfer.PayloadBytes += count;
            page = page[count..];
        }
    }

    private void Header(Tag tag, int length)
    {
        if (length > Limit(tag)) throw new InvalidDataException("Frame too large");
        Span<byte> header = stackalloc byte[5];
        BinaryPrimitives.WriteInt32BigEndian(header, length + 1);
        header[4] = (byte)tag;
        stream.Write(header);
        session.BytesSent += header.Length;
    }

    private void Payload(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var count = Math.Min(bytes.Length, Snapshot.BlockSize);
            stream.Write(bytes[..count]);
            session.BytesSent += count;
            bytes = bytes[count..];
        }
    }

    internal Tag ReadHeader(out int length)
    {
        Span<byte> header = stackalloc byte[5];
        Read(header);
        var tag = (Tag)header[4];
        var framed = BinaryPrimitives.ReadInt32BigEndian(header);
        if (framed < 1 || framed > Limit(tag) + 1) throw new InvalidDataException("Invalid frame length");
        length = framed - 1;
        if (tag == Tag.Error)
        {
            var fault = Json(length, SyncJson.Default.Fault);
            throw new PeerError(fault);
        }
        return tag;
    }

    internal T Receive<T>(Tag expected, JsonTypeInfo<T> type) => Json(Header(expected), type);
    internal T Json<T>(int length, JsonTypeInfo<T> type)
    {
        var buffer = new byte[length];
        Read(buffer);
        return JsonSerializer.Deserialize(buffer, type) ?? throw new InvalidDataException("Empty JSON message");
    }

    internal void Expect(Tag tag) => ReadSignal(Header(tag));
    internal void ReadSignal(int length) => Json(length, SyncJson.Default.Signal);

    internal void ReceivePage(Span<byte> page, Transfer transfer)
    {
        if (Header(Tag.Data) != page.Length) throw new InvalidDataException("Incorrect page length");
        Read(page, transfer);
    }

    private int Header(Tag expected)
    {
        var tag = ReadHeader(out var length);
        if (tag != expected) throw new InvalidDataException($"Expected {expected}, received {tag}");
        return length;
    }

    private void Read(Span<byte> bytes, Transfer? transfer = null)
    {
        while (!bytes.IsEmpty)
        {
            var count = stream.Read(bytes);
            if (count == 0) throw new EndOfStreamException("Peer closed the connection");
            session.BytesReceived += count;
            if (transfer is not null) transfer.PayloadBytes += count;
            bytes = bytes[count..];
        }
    }

    private static int Limit(Tag tag) => tag == Tag.Data ? Snapshot.BlockSize : ControlLimit;
}
