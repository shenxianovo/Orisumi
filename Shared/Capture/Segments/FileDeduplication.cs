using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orisumi.Capture.Segments;

// The cursor and both occurrence counts are committed by the same SegmentRound.
public sealed class FileDeduplication
{
    private readonly record struct Hash128(ulong Lo, ulong Hi)
    {
        internal static Hash128 From(ReadOnlySpan<byte> digest) =>
            new(BinaryPrimitives.ReadUInt64LittleEndian(digest), BinaryPrimitives.ReadUInt64LittleEndian(digest[8..]));
        internal void WriteTo(Span<byte> destination)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(destination, Lo);
            BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], Hi);
        }
        internal string Hex() => string.Create(CultureInfo.InvariantCulture, $"{Hi:x16}{Lo:x16}");
        internal static Hash128 ParseHex(string hex) => hex.Length == 32
            ? new(ulong.Parse(hex.AsSpan(16), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                  ulong.Parse(hex.AsSpan(0, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture))
            : throw new InvalidDataException($"Invalid deduplication hash: {hex}");
    }

    private const int HashBytes = 16;
    private readonly Dictionary<Hash128, int> maximum = [];
    private readonly Dictionary<Hash128, int> current;
    private readonly Dictionary<Hash128, int>? preservedCurrent;
    private readonly string scope;

    public FileDeduplication(SegmentRound round, string fileKey, bool reset, bool preserveCurrent = false)
    {
        scope = "seen:" + fileKey;
        current = [];
        if (round.GetProgress(scope) is not { } saved) return;
        using var json = JsonDocument.Parse(saved);
        var root = json.RootElement;
        var singletons = root.GetProperty("s").GetBytesFromBase64();
        for (var i = 0; i + HashBytes <= singletons.Length; i += HashBytes)
            maximum[Hash128.From(singletons.AsSpan(i, HashBytes))] = 1;
        ReadCounts("m", maximum);
        if (!reset)
        {
            current = new(maximum);
            ReadCounts("c", current);
        }
        else if (preserveCurrent)
        {
            preservedCurrent = new(maximum);
            ReadCounts("c", preservedCurrent);
        }

        void ReadCounts(string name, Dictionary<Hash128, int> target)
        {
            if (!root.TryGetProperty(name, out var counts)) return;
            foreach (var entry in counts.EnumerateObject())
                target[Hash128.ParseHex(entry.Name)] = entry.Value.GetInt32();
        }
    }

    public bool Observe(ReadOnlySpan<byte> utf8Line)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(utf8Line, digest);
        return ObserveHash(Hash128.From(digest));
    }

    public bool Observe(string scopePrefix, ReadOnlySpan<byte> utf8Line)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Encoding.UTF8.GetBytes(scopePrefix));
        Span<byte> sep = [0];
        hasher.AppendData(sep);
        hasher.AppendData(utf8Line);
        Span<byte> digest = stackalloc byte[32];
        hasher.GetHashAndReset(digest);
        return ObserveHash(Hash128.From(digest));
    }

    private bool ObserveHash(Hash128 hash)
    {
        var count = current[hash] = checked(current.GetValueOrDefault(hash) + 1);
        if (count <= maximum.GetValueOrDefault(hash)) return false;
        maximum[hash] = count;
        return true;
    }

    public void Save(SegmentRound round)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            var singles = new byte[HashBytes * maximum.Count(p => p.Value == 1)];
            var offset = 0;
            foreach (var (hash, count) in maximum)
            {
                if (count != 1) continue;
                hash.WriteTo(singles.AsSpan(offset, HashBytes));
                offset += HashBytes;
            }
            json.WriteBase64String("s", singles);
            WriteCounts("m", maximum.Where(p => p.Value > 1));
            var savedCurrent = preservedCurrent ?? current;
            WriteCounts("c", maximum.Where(p => savedCurrent.GetValueOrDefault(p.Key) != p.Value)
                .Select(p => KeyValuePair.Create(p.Key, savedCurrent.GetValueOrDefault(p.Key))));
            json.WriteEndObject();

            void WriteCounts(string name, IEnumerable<KeyValuePair<Hash128, int>> counts)
            {
                var opened = false;
                foreach (var (hash, count) in counts)
                {
                    if (!opened) { json.WriteStartObject(name); opened = true; }
                    json.WriteNumber(hash.Hex(), count);
                }
                if (opened) json.WriteEndObject();
            }
        }
        round.SetProgress(scope, Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length));
    }
}
