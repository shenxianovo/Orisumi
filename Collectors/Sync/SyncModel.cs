using System.Text.Json.Serialization;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

internal sealed record Progress(long RunId, long? AtUtcMs) : IComparable<Progress>
{
    public int CompareTo(Progress? other) => other is null ? 1 : RunId != other.RunId
        ? RunId.CompareTo(other.RunId) : Nullable.Compare(AtUtcMs, other.AtUtcMs);
}

internal sealed record Entry(string Source, string DatabaseId, string Platform, string? HardwareUuid, string? MachineGuid,
    Progress? Progress, long Size)
{
    internal DatabaseHost Identity => new(Platform, HardwareUuid, MachineGuid, DatabaseId);
}

internal sealed record Signal;
internal sealed record Hello(int Protocol, string Instance, string DeviceKey, string Version);
internal sealed record Clock(long T1, long T2 = 0, long T3 = 0);
internal sealed record Sample(long T1, long T2, long T3, long T4);
internal sealed record Request(string Source, string DatabaseId, string[] Blocks);
internal sealed record Metadata(long Size, int PageSize, string Sha256, Progress? Progress);
internal sealed record Block(long Offset, string[] Hashes);
internal sealed record Fault(string Outcome, string Message);

internal sealed class Transfer(string direction, Entry entry)
{
    public string Direction { get; } = direction;
    public string Source { get; } = entry.Source;
    public string DatabaseId { get; } = entry.DatabaseId;
    public string Outcome { get; set; } = "failed";
    public string? Reason { get; set; }
    public long SizeBytes { get; set; } = entry.Size;
    public Progress? Progress { get; set; } = entry.Progress;
    public long Pages { get; set; }
    public long PayloadBytes { get; set; }
}

internal sealed class Session(string role, string endpoint)
{
    public string Role { get; } = role;
    public string PeerEndpoint { get; } = endpoint;
    public Hello? Peer { get; set; }
    public long StartedAtUtcMs { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long EndedAtUtcMs { get; set; }
    public string Outcome { get; set; } = "completed";
    public string? Error { get; set; }
    public long BytesSent { get; set; }
    public long BytesReceived { get; set; }
    public List<Transfer> Transfers { get; } = [];
    public List<Sample> Samples { get; } = [];

    internal void Record(CaptureWriter writer) => writer.Run((cmd, run) =>
    {
        var id = (long)cmd.Scalar("""
            INSERT INTO sync_sessions VALUES(NULL,$p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11)
            RETURNING session_id
            """, run, Role, PeerEndpoint, Peer?.DeviceKey, Peer?.Instance, Peer?.Version, StartedAtUtcMs, EndedAtUtcMs,
            Outcome, Error, BytesSent, BytesReceived)!;
        for (var i = 0; i < Samples.Count; i++)
        {
            var s = Samples[i];
            cmd.InsertRow("sync_clock_samples", id, i, s.T1, s.T2, s.T3, s.T4);
        }
        foreach (var t in Transfers)
            cmd.InsertRow("sync_transfers", id, t.Direction, t.Source, t.DatabaseId, t.Outcome, t.Reason, t.SizeBytes,
                t.Pages, t.PayloadBytes, t.Progress?.RunId, t.Progress?.AtUtcMs);
        return id;
    }, failureScope: "sync");
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(Signal))]
[JsonSerializable(typeof(Hello))]
[JsonSerializable(typeof(Clock))]
[JsonSerializable(typeof(Fault))]
[JsonSerializable(typeof(Entry[]))]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Metadata))]
[JsonSerializable(typeof(Block))]
[JsonSerializable(typeof(long[]))]
[JsonSerializable(typeof(List<Session>))]
[JsonSerializable(typeof(SyncConfig))]
internal sealed partial class SyncJson : JsonSerializerContext;
