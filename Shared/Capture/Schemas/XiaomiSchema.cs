using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

public static class XiaomiSchema
{
    public static StreamSchema Schema { get; } = new("facts", "xiaomi", [
        new("sample", KindShape.Event, 1, false, "replay", "",
            "One revision of a Xiaomi Fitness record, identified by account, metric, sport key, sid and source time. Prefer the latest updated_at, then seq.",
            "Cloud snapshots can be delayed or revised. SIDs can overlap. Missing measurements are not zero. No deletion feed.", [
                new("account", "TEXT", "SHA-256 of the Xiaomi account ID.", NotNull: true),
                new("metric", "TEXT", "Xiaomi data key, or sport for an exercise record.", NotNull: true),
                new("sport_key", "TEXT", "Original key of an exercise record, when supplied."),
                new("sid", "TEXT", "Xiaomi source identifier, if supplied."),
                new("sampled_at", "INTEGER", "Record time reported by Xiaomi. A daily summary can use local midnight.", Unit: "utc_ms", NotNull: true),
                new("updated_at", "INTEGER", "Last cloud modification reported for this revision.", Unit: "utc_ms"),
                new("zone_name", "TEXT", "Time zone of the record as supplied by Xiaomi."),
                new("zone_offset", "INTEGER", "UTC offset in seconds."),
                new("content", "TEXT", "Measurement or summary value as JSON, including nested sleep stages when provided.", NotNull: true)
            ], MinimalEnvelope: true)
    ]);
}
