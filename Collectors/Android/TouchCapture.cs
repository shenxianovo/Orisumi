using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Segments;

namespace Orisumi.Collectors.Android;

// A line of the touch reader, which runs apart from the app (Native/TouchReader.kt). An "alive" line has no ID: it is
// made for the reader's answer and tells that every touch up to that time is in it.
public sealed record TouchLine(long Id, string Kind, long At, int? Finger, int? Rotation, double? X, double? Y, long? Held,
    double? UpX, double? UpY, int? Width, int? Height, string? Error);

// After is the last line stored. Alive is the time up to which the reader is known to have watched, while Open.
internal sealed record TouchCursor(long After, long Alive, bool Open, long Run);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(TouchCursor))]
[JsonSerializable(typeof(TouchLine[]))]
internal partial class TouchJson : JsonSerializerContext;

internal static class TouchCapture
{
    private const string Scope = "touch";

    private static TouchCursor Cursor(SegmentRound round) => round.GetProgress(Scope) is { } text
        ? JsonSerializer.Deserialize(text, TouchJson.Default.TouchCursor)! : new TouchCursor(0, 0, false, 0);

    // If the last read failed, only the time up to the previous answer is confirmed.
    internal static void Interrupt(SegmentRound round)
    {
        var state = Cursor(round);
        if (!state.Open) return;
        round.WriteChannel(state.Alive, Scope, 0, reason: "reader_lost");
        round.SetProgress(Scope, JsonSerializer.Serialize(state with { Open = false }, TouchJson.Default.TouchCursor));
    }

    // Touches cannot be read again later. Whatever the reader did not see is a gap in the channel.
    // A pause can be confirmed while this runs, so its time is asked for after each answer.
    internal static void Read(SegmentStreamWriter writer, long enabledFrom, Func<long> until, Func<long, TouchLine[]?> fetch)
    {
        var state = writer.Run(Cursor, confirm: false);
        while (true)
        {
            var lines = fetch(state.After);
            if (lines == null ? !state.Open : lines.Length == 0) return;
            var limit = until();
            state = writer.Run(round =>
            {
                var next = Append(round, state, lines, enabledFrom, limit);
                round.SetProgress(Scope, JsonSerializer.Serialize(next, TouchJson.Default.TouchCursor));
                return next;
            }, confirm: false, failureScope: Scope);
            if (lines == null || lines[^1].Kind is "alive" or "stop") return;
        }
    }

    private static TouchCursor Append(SegmentRound round, TouchCursor state, TouchLine[]? lines, long enabledFrom, long until)
    {
        var (after, alive, open, _) = state;
        void Open(long at)
        {
            round.WriteChannel(at, Scope, 1, "notification");
            (open, alive) = (true, at);
        }
        void Close(long at, string reason)
        {
            round.WriteChannel(at, Scope, 0, reason: reason);
            open = false;
        }
        // The clock may have been set back.
        if (lines is [.., var last]) alive = Math.Min(alive, last.At);
        // The reader outlives an update of the collector, and each run has channels of its own.
        if (open && state.Run != round.RunId) Open(alive);
        if (lines == null) Close(alive, "reader_lost");
        foreach (var line in lines ?? [])
        {
            // A queued pause takes effect at confirmation, even if the reader answers later.
            after = Math.Max(after, line.Id);
            if (line.At < enabledFrom || line.At >= until && line.Kind != "stop") continue;
            if (line.Kind == "start")
            {
                if (open) Close(alive, "reader_lost");
                Open(line.At);
            }
            // A reader that could not be reached was still watching when it answers without a new start.
            else if (!open && line.Kind is "press" or "alive") Open(Math.Max(alive, enabledFrom));
            switch (line.Kind)
            {
                case "press":
                    var lifted = line.Held is long held && line.At + held < until;
                    round.WriteEvent("touch_press", line.At, new Dictionary<string, object?>
                    {
                        ["finger"] = line.Finger, ["x"] = line.X, ["y"] = line.Y, ["rotation"] = line.Rotation,
                        ["held_ms"] = lifted ? line.Held : null, ["up_x"] = lifted ? line.UpX : null, ["up_y"] = lifted ? line.UpY : null
                    }, eventAtUtcMs: line.At);
                    break;
                case "screen":
                    round.ReconcileSnapshot("system", "screen", line.At, new Dictionary<string, IReadOnlyDictionary<string, object?>>
                    {
                        [""] = new Dictionary<string, object?> { ["screen_width"] = line.Width, ["screen_height"] = line.Height }
                    }, writeCoverage: false);
                    break;
                case "failed":
                    round.WriteCoverage(Scope, "read", line.At, line.At, "read_failed", line.Error);
                    break;
                case "stop" when open:
                    Close(Math.Min(line.At, until), "stopped");
                    break;
            }
            alive = Math.Max(alive, Math.Min(line.At, until));
        }
        return new(after, alive, open, round.RunId);
    }
}
