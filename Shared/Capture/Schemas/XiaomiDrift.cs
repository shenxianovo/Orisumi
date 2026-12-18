namespace Orisumi.Capture.Schemas;

public static partial class DriftSchemas
{
    public static readonly string[] XiaomiMetrics =
    [
        "heart_rate", "resting_heart_rate", "single_heart_rate", "spo2", "stress", "sleep", "sleep_hrv", "hrv",
        "steps", "calories", "intensity", "valid_stand", "vitality", "abnormal_heart_beat", "sport"
    ];

    private static readonly DriftPolicy Xiaomi = new DriftPolicy.Declared(
        XiaomiMetrics.Select(key => new Variant("key", key, "Keep the complete measurement value.",
            ["key", "sid", "time", "update_time", "zone_name", "zone_offset", "value"]) { ObjectPath = "record" }).ToArray(),
        [new("page", ["data_list", "sport_records", "has_more", "next_key"])],
        [new("sample")]);
}
