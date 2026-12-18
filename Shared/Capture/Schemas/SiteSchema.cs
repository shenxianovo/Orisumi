using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

internal static class SiteSchema
{
    internal static KindSpec Sync(bool riskBlocked) =>
        new("sync", KindShape.Event, 1, false, "mixed", "",
            "One background list refresh.", "Match visits by run profile, URL and inclusive time range. A skipped refresh has no tab.", [
            new("sync_id", "TEXT", "Refresh UUID.", NotNull: true),
            new("trigger", "TEXT", "alarm or manual.", NotNull: true),
            new("browser_session", "TEXT", "Chrome session ID.", NotNull: true),
            new("tab_id", "INTEGER", "Background Chrome tab ID."),
            new("started_at", "INTEGER", "Refresh start.", Unit: "utc_ms", NotNull: true),
            new("ended_at", "INTEGER", "Refresh end.", Unit: "utc_ms", NotNull: true),
            new("urls_json", "TEXT", "JSON array of navigated HTTPS URLs.", NotNull: true),
            new("result", "TEXT", riskBlocked
                ? "anchor_reached, anchor_missing, empty, failed, risk_blocked, skipped_no_account or skipped_no_window."
                : "anchor_reached, anchor_missing, empty, failed, skipped_no_account or skipped_no_window.", NotNull: true)]);
}
