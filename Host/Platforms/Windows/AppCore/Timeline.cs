using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orisumi.App;

// What `orisumi capture coverage --this-host` reports, turned into the lanes of the window's day, as the macOS app
// (Host/Platforms/MacOS/App/Sources/OrisumiApp/Coverage.swift) draws them.

internal sealed class CoverageReport
{
    public List<SourceEvidence> Sources { get; init; } = [];
}

internal sealed class SourceEvidence
{
    public string Source { get; init; } = "";
    public string? Database { get; init; }
    public bool ThisHost { get; init; }
    public List<EvidenceRow> Evidence { get; init; } = [];
}

internal sealed class EvidenceRow
{
    public string Scope { get; init; } = "";
    public long StartedAtUtcMs { get; init; }
    public long? StoppedAtUtcMs { get; init; }
    [JsonPropertyName("evidence")] public string Kind { get; init; } = "";
    public string? Detail { get; init; }
    public long? RunId { get; init; }
    public long? ConfirmedUntilUtcMs { get; init; }
    public string? ProfileId { get; init; }
    public string? Browser { get; init; }

    internal string ChannelId => string.Join('/', new[] { Browser, ProfileId, Scope }.OfType<string>());

    internal string ChannelName
    {
        get
        {
            var name = Presentation.ChannelTitle(Scope);
            if (ProfileId is null) return name;
            var profile = ProfileId.Length > 12 ? $"Profile {ProfileId[..8]}" : ProfileId;
            return Scope == "browser" ? profile : $"{name} · {profile}";
        }
    }
}

internal enum MarkKind { On, Warning, Failure }

/// A span or an instant on a lane, in UTC milliseconds.
internal sealed record Mark(long Start, long End, MarkKind Kind, string Help);

internal sealed record Lane(string Id, string Scope, string Name, List<Mark> Marks, string? CurrentProblem)
{
    internal int Order => Array.IndexOf(Presentation.ChannelOrder, Scope) is var index and >= 0 ? index : Presentation.ChannelOrder.Length;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(CoverageReport))]
internal sealed partial class CoverageJson : JsonSerializerContext;

internal static class Timeline
{
    /// A run confirmed within the stale limit is drawn up to now.
    private const long StaleMs = 5 * 60_000;
    /// Runs that touch within a minute are one bar, so restarts don't break it.
    private const long JoinMs = 60_000;

    // The capture_runs arms of the coverage views. The same scopes also carry read failures, and run_id is shared by
    // channel rows.
    private static readonly Dictionary<string, string> RunScopes = new()
    {
        ["macos"] = "foreground", ["windows"] = "foreground", ["browser"] = "browser", ["claude"] = "project_logs", ["codex"] = "import", ["antigravity"] = "antigravity",
    };
    private static readonly HashSet<string> Availability = ["available", "unavailable", "snapshot_timeout"];
    private static readonly HashSet<string> Gaps = ["delivery_rejected", "reconciliation_changed"];

    internal static CoverageReport Parse(string json) =>
        JsonSerializer.Deserialize(json, CoverageJson.Default.CoverageReport) ?? throw new JsonException("Empty coverage.");

    /// Local midnight before and after the moment, in UTC milliseconds; a day with a clock change isn't 24 hours.
    internal static (long Start, long End) Day(long nowUtcMs, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var date = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(nowUtcMs), zone).Date;
        return (FirstOccurrence(date, zone), FirstOccurrence(date.AddDays(1), zone));
    }

    internal static double TickFraction(int hour, long start, long end, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var date = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(start), zone).Date;
        var tick = FirstOccurrence(date.AddHours(hour), zone);
        return (tick - start) / (double)(end - start);
    }

    private static long FirstOccurrence(DateTime local, TimeZoneInfo zone)
    {
        // On a repeated midnight the larger offset is the earlier instant.
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUnixTimeMilliseconds();
    }

    internal static TimeSpan CoverageInterval(long now, TimeZoneInfo? zone = null) =>
        TimeSpan.FromMilliseconds(Math.Min(60_000, Day(now, zone).End - now));

    /// The source's own lane: when it ran, where a run failed, and when a read failed.
    internal static List<Mark> SourceLane(CoverageReport coverage, string source, long dayStart, long dayEnd, long now, Collector? collector = null)
    {
        var spans = Runs(coverage, source, dayStart, now, collector).ToList();
        var marks = Merged(spans.Select(span => new Mark(span.Start, span.End, MarkKind.On, "")), now);
        foreach (var span in spans.Where(span => span.Row.Kind == "failed"))
            marks.Add(new(span.End, span.End, MarkKind.Failure, Lines($"Run failed at {Presentation.ClockText(span.End)}", span.Row.Detail)));
        foreach (var row in Rows(coverage, source).Select(item => item.Row).Where(row => row.Kind == "read_failed" && row.StartedAtUtcMs >= dayStart && row.StartedAtUtcMs < dayEnd))
            marks.Add(new(row.StartedAtUtcMs, row.StartedAtUtcMs, MarkKind.Warning,
                Lines($"Read failed at {Presentation.ClockText(row.StartedAtUtcMs)}", row.ChannelName, row.Detail)));
        return marks;
    }

    /// One lane per channel that reports availability, such as window titles or a browser profile's tabs.
    internal static List<Lane> ChannelLanes(CoverageReport coverage, string source, long dayStart, long now, Collector? collector = null)
    {
        // An open row lasts as long as its run; a run that is still confirmed lasts until now.
        var runEnds = Runs(coverage, source, dayStart, now, collector)
            .ToDictionary(span => (span.Database, span.Row.RunId), span => span.End);
        var rows = Rows(coverage, source).Where(item => Availability.Contains(item.Row.Kind) || Gaps.Contains(item.Row.Kind));
        var lanes = new List<Lane>();
        foreach (var group in rows.GroupBy(item => item.Row.ChannelId))
        {
            var marks = new List<Mark>();
            EvidenceRow? currentRow = null;
            foreach (var (database, row) in group)
            {
                var hasRun = runEnds.TryGetValue((database, row.RunId), out var runEnd);
                // The view closes superseded states by run_sequence, including ties in wall time.
                if (hasRun && runEnd == now && row.StoppedAtUtcMs is null && row.StartedAtUtcMs < now &&
                    (currentRow is null || currentRow.StartedAtUtcMs < row.StartedAtUtcMs)) currentRow = row;
                if (Expected(row)) continue;
                var start = Math.Max(dayStart, row.StartedAtUtcMs);
                var end = Math.Min(now, row.StoppedAtUtcMs ?? (hasRun ? runEnd : row.StartedAtUtcMs));
                if (end < start || start >= now) continue;
                var on = row.Kind == "available";
                var what = on ? "Available" : row.Kind == "unavailable" ? "Unavailable" : Presentation.Humanized(row.Kind);
                var span = end > start
                    ? $"{Presentation.ClockText(start)} – {(row.StoppedAtUtcMs is null && end == now ? "now" : Presentation.ClockText(end))}"
                    : Presentation.ClockText(start);
                marks.Add(new(start, end, on ? MarkKind.On : MarkKind.Warning,
                    Lines(span, row.Detail is { } detail ? $"{what} · {Presentation.Humanized(detail)}" : what)));
            }
            if (marks.Count == 0) continue;
            var first = group.First().Row;
            var current = currentRow is { Kind: not "available" } latest && !Expected(latest)
                ? (latest.Detail is { } reason ? $"{latest.ChannelName}: {Presentation.Humanized(reason)}" : latest.ChannelName) +
                    $" since {Presentation.TimeText(latest.StartedAtUtcMs, now)}"
                : null;
            lanes.Add(new(group.Key, first.Scope, first.ChannelName, Merged(marks, now), current));
        }
        return [.. lanes.OrderBy(lane => lane.Order).ThenBy(lane => lane.Name, StringComparer.Ordinal)];
    }

    /// A source the CLI calls fine needs attention too while one of its channels is down; only the window knows that.
    internal static Severity SeverityOf(Collector collector, IEnumerable<Lane> lanes) =>
        Presentation.SeverityOf(collector) == Severity.Ok && lanes.Any(lane => lane.CurrentProblem is not null)
            ? Severity.Warning : Presentation.SeverityOf(collector);

    /// The headline once the channels are known: the CLI's headline, counting a source with a channel down as one that
    /// needs attention.
    internal static string Headline(CaptureStatus status, Func<Collector, IEnumerable<Lane>> lanes)
    {
        var collectors = status.Collectors;
        var total = collectors.Count;
        if (total == 0) return "No sources installed";
        var severities = collectors.Select(collector => (collector, Severity: SeverityOf(collector, lanes(collector)))).ToList();
        var unhealthy = severities.Where(item => item.Severity != Severity.Ok).ToList();
        var stopped = unhealthy.Where(item => item.Severity == Severity.Stopped).ToList();
        string Name(int index) => Presentation.DisplayName(unhealthy[index].collector.Name);
        if (unhealthy.Count == 0) return total == 1 ? $"{Presentation.DisplayName(collectors[0].Name)} capturing" : $"All {total} sources capturing";
        if (stopped.Count == total) return "Capture stopped";
        if (stopped.Count == unhealthy.Count) return stopped.Count == 1 ? $"{Name(0)} stopped" : $"{stopped.Count} of {total} sources stopped";
        return unhealthy.Count == 1 ? $"{Name(0)} needs attention" : $"{unhealthy.Count} sources need attention";
    }

    // While the session is locked or the machine sleeps there is nothing to read, and with no focused window there is no
    // title: a plain gap, not a warning. macOS says session_paused; Windows says which of these it is.
    private static readonly HashSet<string> ExpectedGaps = ["session_paused", "session_inactive", "system_sleep", "no_focused_window"];

    private static bool Expected(EvidenceRow row) => row.Kind == "unavailable" && row.Detail is { } detail && ExpectedGaps.Contains(detail);

    private sealed record RunSpan(string? Database, long Start, long End, EvidenceRow Row);

    // Copies from other devices sit in the same store, but the window shows this machine's capture.
    private static IEnumerable<(string? Database, EvidenceRow Row)> Rows(CoverageReport coverage, string source) =>
        coverage.Sources.Where(evidence => evidence.ThisHost && evidence.Source == source).SelectMany(db => db.Evidence.Select(row => (db.Database, row)));

    private static IEnumerable<RunSpan> Runs(CoverageReport coverage, string source, long from, long to, Collector? collector)
    {
        var running = collector?.Name == source ? collector.RunningRun : null;
        foreach (var (database, row) in Rows(coverage, source))
        {
            if (row.RunId is not { } run || row.Kind is not ("unconfirmed" or "completed" or "failed") ||
                RunScopes.TryGetValue(source, out var scope) && scope != row.Scope) continue;
            var start = Math.Max(from, row.StartedAtUtcMs);
            long end;
            if (row.StoppedAtUtcMs is { } stopped) end = Math.Min(stopped, to);
            else if (row.ConfirmedUntilUtcMs is { } confirmed) end = to - confirmed < StaleMs ? to : confirmed;
            else if (running is not null && running.Database == database && running.RunId == run &&
                running.StartedAtUtcMs == row.StartedAtUtcMs) end = to;
            else continue;
            if (start < end) yield return new(database, start, end, row);
        }
    }

    /// Joins available spans that touch and describes each joined span by its own start and end.
    private static List<Mark> Merged(IEnumerable<Mark> marks, long now)
    {
        var result = new List<Mark>();
        foreach (var mark in marks.OrderBy(mark => mark.Start))
        {
            if (mark.Kind == MarkKind.On && result.Count > 0 && result[^1].Kind == MarkKind.On && mark.Start - result[^1].End < JoinMs)
                result[^1] = result[^1] with { End = Math.Max(result[^1].End, mark.End) };
            else result.Add(mark);
        }
        return [.. result.Select(mark => mark.Kind != MarkKind.On ? mark : mark with
        {
            Help = $"{Presentation.ClockText(mark.Start)} – {(mark.End == now ? "now" : Presentation.ClockText(mark.End))} · " +
                Presentation.Elapsed(mark.Start, mark.End),
        })];
    }

    private static string Lines(params string?[] lines) => string.Join('\n', lines.OfType<string>());
}
