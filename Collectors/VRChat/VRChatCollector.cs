using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Collectors.VRChat;

internal static class VRChatCollector
{
    internal static readonly Collector Collector = new("vrchat", typeof(VRChatCollector).Assembly);
    private const string NameFormat = "'output_log_'yyyy-MM-dd_HH-mm-ss";

    internal static async Task Watch(string store, CancellationToken stop)
    {
        var directory = Environment.GetEnvironmentVariable("VRCHAT_LOG_DIR");
        if (string.IsNullOrWhiteSpace(directory))
            directory = Path.Combine(Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))!,
                "LocalLow", "VRChat", "VRChat");
        directory = Path.GetFullPath(directory);
        using var writer = new SegmentStreamWriter(store, VRChatSchema.Schema, Collector.Identity);
        // Check the committed prefix on startup and periodically. Normal active polls read only the append.
        var sinceReconcile = new Stopwatch();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var reconcile = !sinceReconcile.IsRunning || sinceReconcile.Elapsed >= TimeSpan.FromMinutes(1);
                Capture(writer, directory, TimeZoneInfo.Local, reconcile, stop);
                if (reconcile) sinceReconcile.Restart();
                var processes = Process.GetProcessesByName("VRChat");
                foreach (var process in processes) process.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(processes.Length > 0 ? 5 : 60), stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) { writer.Stop(error); throw; }
    }

    internal static void Capture(SegmentStreamWriter writer, string directory, TimeZoneInfo zone, bool reconcile = true,
        CancellationToken stop = default)
    {
        SortedDictionary<string, DateTime> logs = new(StringComparer.Ordinal);
        try
        {
            foreach (var path in Directory.GetFiles(directory, "output_log_*.txt"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (DateTime.TryParseExact(name, NameFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
                    logs.Add(name, start);
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            writer.RecordReadFailure(error, "directory");
            return;
        }

        var missing = writer.Run(round => round.GetStates("source_file", key => !logs.ContainsKey(key))
            .Where(pair => !Equals(pair.Value.Values.GetValueOrDefault("kind"), "missing"))
            .Select(pair => pair.Key).ToArray(), confirm: logs.Count == 0);
        foreach (var name in missing)
        {
            stop.ThrowIfCancellationRequested();
            writer.Run(round => MarkMissing(round, name, Cursor(round, name)), failureScope: name);
        }
        foreach (var (name, start) in logs)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                writer.Run(round =>
                {
                    var previous = Cursor(round, name);
                    JsonlReader reader;
                    try { reader = new(Path.Combine(directory, name + ".txt"), trackCommittedPrefix: true, stop: stop); }
                    catch (FileNotFoundException) { return MarkMissing(round, name, previous); }
                    catch (DirectoryNotFoundException) { return MarkMissing(round, name, previous); }
                    using (reader) Read(round, reader, name, start, zone, reconcile, previous);
                    return 0;
                }, failureScope: name);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                // Run has rolled back this file's facts and cursor and recorded the failure.
            }
        }
    }

    private static void Read(SegmentRound round, JsonlReader reader, string name, DateTime start, TimeZoneInfo zone,
        bool reconcile, LogCursor? previous)
    {
        var plan = reader.Plan(previous?.File, reconcile);
        var reason = SourceFileState.Reason(plan, previous?.File, previous?.Present == true, reader.Path);
        if (reason != null)
            SourceFileState.Write(round, name, reader.Path, reason, reader.Identity, previous?.File.Offset, reader.Length);
        if (previous == null)
        {
            var time = LocalTime(start, zone);
            round.WriteState("launch", name, "set", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "replay",
                new Dictionary<string, object?> { ["started_at"] = time.ToUnixTimeMilliseconds(), ["utc_offset_min"] = (long)time.Offset.TotalMinutes },
                eventAtUtcMs: time.ToUnixTimeMilliseconds());
        }
        if (plan.Change == JsonlChange.Unchanged)
        {
            if (reason != null) Save(round, name, previous! with { Present = true, File = previous.File with { Path = reader.Path } });
            return;
        }

        var state = plan.Resets ? new ParserState() : previous!.State;
        var seen = new FileDeduplication(round, name, plan.Resets);
        var parser = new LogParser(round, name, state, seen, zone);
        var file = reader.Read(plan, parser.Line, previous?.File).Cursor;
        parser.EndRead();
        seen.Save(round);
        Save(round, name, new(file, true, state));
    }

    internal static DateTimeOffset LocalTime(DateTime local, TimeZoneInfo zone) =>
        new(local, zone.GetUtcOffset(local));

    private static LogCursor? Cursor(SegmentRound round, string name) =>
        round.GetProgress("cursor:" + name) is { } json ? JsonSerializer.Deserialize(json, LogJson.Default.LogCursor) : null;

    private static void Save(SegmentRound round, string name, LogCursor cursor) =>
        round.SetProgress("cursor:" + name, JsonSerializer.Serialize(cursor, LogJson.Default.LogCursor));

    private static int MarkMissing(SegmentRound round, string name, LogCursor? cursor)
    {
        if (cursor is { Present: true })
        {
            SourceFileState.Write(round, name, cursor.File.Path, "missing", cursor.File.Identity, cursor.File.Offset, null);
            Save(round, name, cursor with { Present = false });
        }
        return 0;
    }
}

internal sealed record LogCursor(JsonlCursor File, bool Present, ParserState State);

internal sealed class ParserState
{
    public string? Location { get; set; }
    // The room just left: VRChat logs everyone's OnPlayerLeft, including mine, after OnLeftRoom.
    public string? LeftLocation { get; set; }
    public string? Microphone { get; set; }
    public string? WorldName { get; set; }
    public PendingEntry? Pending { get; set; }
}

internal sealed record PendingEntry(int Line, string Header, string Kind, List<string> Continuations);

[JsonSerializable(typeof(LogCursor))]
internal partial class LogJson : JsonSerializerContext;
