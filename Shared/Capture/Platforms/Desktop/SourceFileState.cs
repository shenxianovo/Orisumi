using Orisumi.Capture.Storage;

namespace Orisumi.Capture.Segments;

public static class SourceFileState
{
    public static string? Reason(JsonlReadPlan plan, JsonlCursor? previous, bool present, string path) =>
        plan.Resets ? plan.Change.ToString().ToLowerInvariant() :
        !present ? "resumed" : previous?.Path != path ? "moved" : null;

    public static void Write(SegmentRound round, string key, string path, string reason, string identity,
        long? previousOffset, long? length) =>
        round.WriteState("source_file", key, "set", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), reason,
            new Dictionary<string, object?>
            {
                ["path"] = path, ["kind"] = reason, ["file_identity"] = identity,
                ["previous_offset"] = previousOffset, ["observed_length"] = length,
            }, unknownFields: length == null ? ["observed_length"] : null);
}
