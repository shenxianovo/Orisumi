using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class SyncSchema
{
    public static StreamSchema Schema { get; } = new("facts", "sync", [
        new("session", KindShape.Event, 1, false, "notify", "", "Peer synchronization session.", "", [
            new("session_id", "TEXT", "Session correlation ID.", NotNull: true),
            new("role", "TEXT", "Initiator or responder.", NotNull: true),
            new("peer_endpoint", "TEXT", "Peer endpoint.", NotNull: true),
            new("peer_device_key", "TEXT", "Peer device key."),
            new("peer_instance", "TEXT", "Peer instance."),
            new("peer_version", "TEXT", "Peer version."),
            new("started_at", "INTEGER", "Started at.", Unit: "utc_ms", NotNull: true),
            new("ended_at", "INTEGER", "Ended at.", Unit: "utc_ms", NotNull: true),
            new("outcome", "TEXT", "Completed, failed, refused or busy.", NotNull: true),
            new("error", "TEXT", "Error."),
            new("bytes_sent", "INTEGER", "Bytes sent.", NotNull: true),
            new("bytes_received", "INTEGER", "Bytes received.", NotNull: true)], MinimalEnvelope: true),
        new("clock_sample", KindShape.Event, 1, false, "notify", "", "Four timestamps from one peer clock exchange.", "", [
            new("session_id", "TEXT", "Session correlation ID.", NotNull: true),
            new("sample_index", "INTEGER", "Sample index.", NotNull: true),
            new("local_sent_us", "INTEGER", "Request sent by initiator.", Unit: "utc_us", NotNull: true),
            new("peer_received_us", "INTEGER", "Request received by responder.", Unit: "utc_us", NotNull: true),
            new("peer_sent_us", "INTEGER", "Response sent by responder.", Unit: "utc_us", NotNull: true),
            new("local_received_us", "INTEGER", "Response received by initiator.", Unit: "utc_us", NotNull: true)], MinimalEnvelope: true),
        new("transfer", KindShape.Event, 1, false, "notify", "", "One segment transfer decision.", "", [
            new("session_id", "TEXT", "Session correlation ID.", NotNull: true),
            new("direction", "TEXT", "Pull or push.", NotNull: true),
            new("category", "TEXT", "Category.", NotNull: true),
            new("source", "TEXT", "Source.", NotNull: true),
            new("stream_id", "TEXT", "Stream id.", NotNull: true),
            new("segment", "TEXT", "Segment file name, including its revision.", NotNull: true),
            new("mode", "TEXT", "sealed_zstd for a sealed file, hot_pages for a page delta.", NotNull: true),
            new("outcome", "TEXT", "Created, replaced, superseded, refused or failed.", NotNull: true),
            new("reason", "TEXT", "Reason."),
            new("size_bytes", "INTEGER", "Uncompressed snapshot size.", Unit: "bytes"),
            new("pages", "INTEGER", "Pages.", NotNull: true),
            new("payload_bytes", "INTEGER", "Transferred data frame payload.", Unit: "bytes", NotNull: true),
            new("progress_run", "INTEGER", "Progress run."),
            new("progress_seq", "INTEGER", "Progress seq."),
            new("progress_at", "INTEGER", "Progress at.", Unit: "utc_ms")], MinimalEnvelope: true),
    ]);
}
