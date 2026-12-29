using System.Text.Json.Serialization;
using Orisumi.Capture.Storage;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Collectors.Sync;

internal sealed record Progress(long Run, long Seq, long? AtUtcMs, long WriteVersion);

internal sealed record Entry(string Category, string Source, string StreamId, int SegmentNo, int Revision, string Month,
    string Platform, string? HardwareUuid, string? MachineGuid, Progress Progress, long Size, bool Sealed, string? Sha256, long? MaxTimeMs,
    bool RequireSubscription = false)
{
    internal string Segment => FormattableString.Invariant($"{SegmentNo:D6}-{Month}.r{Revision}.sqlite");
    internal DatabaseHost Identity => new(Platform, HardwareUuid, MachineGuid);
}

internal sealed record Signal;
// Refused is why the receiver left out something it was offered. The sender would otherwise take it for up to date.
internal sealed record CatalogEnd([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Fault? Refused = null);
internal sealed record Hello(int Protocol, string Instance, string? DeviceKey, string Identity, int Contract)
{
    internal const int CurrentProtocol = 5;
}
internal sealed record Clock(long T1, long T2 = 0, long T3 = 0);
internal sealed record Sample(long T1, long T2, long T3, long T4);
// Have is the last sequence number the receiver holds of the stream. Senders use it to say how many records are new.
internal sealed record Request(int EntryIndex, string[] Blocks, long Have);
internal sealed record Metadata(long Size, int PageSize, string Sha256, bool Sealed, Progress Progress);
internal sealed record Block(long Offset, string[] Hashes);
internal sealed record Fault(string Outcome, string Code, string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null)
{
    internal static Fault From(Exception error, string? source = null) => error switch
    {
        Refusal refusal => new("refused", refusal.Code, refusal.Message, refusal.Source ?? source),
        PeerError peer => peer.Fault,
        _ => new("failed", "io_error", error.Message, source)
    };
}

internal sealed class Transfer(string direction, Entry entry)
{
    public string Direction { get; } = direction;
    public string Source { get; } = entry.Source;
    public string Category { get; } = entry.Category;
    [JsonPropertyName("stream")]
    public string StreamId { get; } = entry.StreamId;
    public string Segment { get; } = entry.Segment;
    public string Mode { get; } = entry.Sealed ? "sealed_zstd" : "hot_pages";
    public string Outcome { get; set; } = "failed";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonCode { get; set; }
    public string? Reason { get; set; }
    public long SizeBytes { get; set; } = entry.Size;
    public Progress? Progress { get; set; } = entry.Progress;
    public long Pages { get; set; }
    public long PayloadBytes { get; set; }

    internal void Reject(Fault fault) => (Outcome, ReasonCode, Reason) = (fault.Outcome, fault.Code, fault.Message);
}

internal sealed class Session(string role, string endpoint)
{
    public string SessionId { get; } = Guid.NewGuid().ToString();
    public string Role { get; } = role;
    public string PeerEndpoint { get; } = endpoint;
    public Hello? Peer { get; set; }
    public long StartedAtUtcMs { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long EndedAtUtcMs { get; set; }
    public string Outcome { get; set; } = "completed";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorSource { get; set; }
    public string? Error { get; set; }
    public long BytesSent { get; set; }
    public long BytesReceived { get; set; }
    public List<Transfer> Transfers { get; } = [];
    public List<Sample> Samples { get; } = [];

    // How far the sending has got, read by another thread while it runs. The receiver records what arrived.
    internal SyncStage Stage { get; set; }
    internal double Fraction { get; set; }
    internal long Sending { get; set; }
    internal long Sent { get; set; }
    internal long? SendingFrom { get; set; }
    internal long? SendingUntil { get; set; }

    internal void Record(SegmentStreamWriter writer) => writer.Run(round =>
    {
        round.WriteEvent("session", EndedAtUtcMs, new Dictionary<string, object?>
        {
            ["session_id"] = SessionId,
            ["role"] = Role,
            ["peer_endpoint"] = PeerEndpoint,
            ["peer_device_key"] = Peer?.DeviceKey,
            ["peer_instance"] = Peer?.Instance,
            ["peer_identity"] = Peer?.Identity,
            ["started_at"] = StartedAtUtcMs,
            ["ended_at"] = EndedAtUtcMs,
            ["outcome"] = Outcome,
            ["error_code"] = ErrorCode,
            ["error_source"] = ErrorSource,
            ["error"] = Error,
            ["bytes_sent"] = BytesSent,
            ["bytes_received"] = BytesReceived
        }, eventAtUtcMs: StartedAtUtcMs);
        for (var i = 0; i < Samples.Count; i++)
        {
            var s = Samples[i];
            round.WriteEvent("clock_sample", EndedAtUtcMs, new Dictionary<string, object?>
            {
                ["session_id"] = SessionId,
                ["sample_index"] = i,
                ["local_sent_us"] = s.T1,
                ["peer_received_us"] = s.T2,
                ["peer_sent_us"] = s.T3,
                ["local_received_us"] = s.T4
            });
        }
        foreach (var t in Transfers)
            round.WriteEvent("transfer", EndedAtUtcMs, new Dictionary<string, object?>
            {
                ["session_id"] = SessionId,
                ["direction"] = t.Direction,
                ["category"] = t.Category,
                ["source"] = t.Source,
                ["stream_id"] = t.StreamId,
                ["segment"] = t.Segment,
                ["mode"] = t.Mode,
                ["outcome"] = t.Outcome,
                ["reason_code"] = t.ReasonCode,
                ["reason"] = t.Reason,
                ["size_bytes"] = t.SizeBytes,
                ["pages"] = t.Pages,
                ["payload_bytes"] = t.PayloadBytes,
                ["progress_run"] = t.Progress?.Run,
                ["progress_seq"] = t.Progress?.Seq,
                ["progress_at"] = t.Progress?.AtUtcMs,
                ["progress_write_version"] = t.Progress?.WriteVersion
            });
        return true;
    }, failureScope: "sync");
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(Signal))]
[JsonSerializable(typeof(CatalogEnd))]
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
