using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Collectors.Valorant;

internal static class ValorantCollector
{
    internal static readonly Collector Collector = new("valorant", typeof(ValorantCollector).Assembly);
    private const string Active = "ShooterGame.log";

    internal static async Task Watch(string store, CancellationToken stop)
    {
        using var writer = new SegmentStreamWriter(store, ValorantSchema.Schema, Collector.Identity);
        try
        {
            var global = Environment.GetEnvironmentVariable("VALORANT_GLOBAL_LOG_DIR") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VALORANT", "Saved", "Logs");
            var poll = 0;
            while (!stop.IsCancellationRequested)
            {
                var reconcile = poll++ % 12 == 0;
                Capture(writer, "global", global, reconcile, stop);
                try
                {
                    var cn = Environment.GetEnvironmentVariable("VALORANT_CN_LOG_DIR") ??
                        (OperatingSystem.IsWindows() ? WeGameLogs() : null);
                    Capture(writer, "cn", cn, reconcile, stop);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    writer.RecordReadFailure(error, "cn");
                }
                await Task.Delay(TimeSpan.FromSeconds(5), stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) { writer.Stop(error); throw; }
    }

    [SupportedOSPlatform("windows")]
    private static string? WeGameLogs()
    {
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\无畏契约";
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var game = root.OpenSubKey(key);
            if (game == null) continue;
            var location = game.GetValue("InstallLocation") as string;
            if (string.IsNullOrWhiteSpace(location) && game.GetValue("UninstallString") is string uninstall)
            {
                var end = uninstall.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (end >= 0) location = Path.GetDirectoryName(uninstall[..(end + 4)].TrimStart('"'));
            }
            if (!string.IsNullOrWhiteSpace(location))
                return Path.Combine(location.Trim('"'), "live", "ShooterGame", "Saved", "Logs");
        }
        return null;
    }

    internal static void Capture(SegmentStreamWriter writer, string edition, string? directory,
        bool reconcile = true, CancellationToken stop = default)
    {
        string[] logs = [];
        try
        {
            if (!string.IsNullOrWhiteSpace(directory))
                logs = Directory.GetFiles(Path.GetFullPath(directory), reconcile ? "ShooterGame*.log" : Active)
                    .Where(path => Path.GetFileName(path) == Active || Path.GetFileName(path).StartsWith("ShooterGame-backup-", StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal).ToArray();
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            writer.RecordReadFailure(error, edition);
            return;
        }

        var found = new HashSet<string>();
        var complete = true;
        foreach (var path in logs)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                var key = writer.Run(round =>
                {
                    using var reader = new JsonlReader(path, trackCommittedPrefix: true, stop: stop);
                    var header = reader.HeaderLines(2);
                    if (header.Length < 2 && reader.Length < 4096) return null;
                    if (!Opening(header, out var opened))
                    {
                        new DriftProbe(round, $"{edition}:{Path.GetFileName(path)}:1").Broken("log.header");
                        return null;
                    }
                    // The game copies the active file to a new name and reuses the old path and file ID.
                    var launch = $"{edition}:{opened.ToUnixTimeSeconds()}";
                    Read(round, reader, edition, launch, opened, reconcile && Path.GetFileName(path) == Active);
                    return launch;
                }, failureScope: edition);
                if (key != null) found.Add(key);
                else if (Path.GetFileName(path) == Active) complete = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                // This file's transaction rolled back. Do not mistake a failed read for a deletion.
                complete = false;
            }
        }
        if (!complete || !reconcile) return;
        writer.Run(round =>
        {
            foreach (var (key, state) in round.GetStates("source_file", key =>
                key.StartsWith(edition + ":", StringComparison.Ordinal) && !found.Contains(key)))
            {
                if (Equals(state.Values["kind"], "missing") || Cursor(round, key) is not { } previous) continue;
                var file = previous.File;
                SourceFileState.Write(round, key, file.Path, "missing", file.Identity, file.Offset, null);
                if (!previous.State.Closed && Path.GetFileName(file.Path) == Active)
                {
                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    round.WriteCoverage(key, "replay", now, now, "source_missing");
                }
            }
            return 0;
        });
    }

    private static bool Opening(string[] header, out DateTimeOffset opened)
    {
        opened = default;
        const string zone = "Time Zone UTC/GMT ";
        if (header.Length < 2 || !header[1].StartsWith(zone, StringComparison.Ordinal) ||
            !DateTime.TryParseExact(header[0], "'Log file open, 'MM/dd/yy HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var local)) return false;
        var offset = header[1][zone.Length..].Trim();
        if (!TimeSpan.TryParseExact(offset.TrimStart('+', '-'), @"h\:mm", CultureInfo.InvariantCulture, out var delta) ||
            delta > TimeSpan.FromHours(14)) return false;
        opened = new(local, offset.StartsWith('-') ? -delta : delta);
        return true;
    }

    private static LogCursor? Cursor(SegmentRound round, string key) =>
        round.GetProgress("cursor:" + key) is { } json ? JsonSerializer.Deserialize(json, LogJson.Default.LogCursor) : null;

    private static void Read(SegmentRound round, JsonlReader reader, string edition, string launch, DateTimeOffset opened, bool reconcile)
    {
        var previous = Cursor(round, launch);
        var plan = reader.Plan(previous?.File, reconcile && previous?.State.Closed != true);
        var present = previous != null && !Equals(round.GetState("source_file", launch)?.Values["kind"], "missing");
        var reason = SourceFileState.Reason(plan, previous?.File, present, reader.Path);
        if (reason != null)
            SourceFileState.Write(round, launch, reader.Path, reason, reader.Identity, previous?.File.Offset, reader.Length);
        if (plan.Change == JsonlChange.Unchanged && reason == null) return;

        var state = plan.Resets ? new ParserState() : previous!.State;
        var seen = new FileDeduplication(round, launch, plan.Resets);
        var parser = new LogParser(round, edition, launch, opened, state, seen);
        var file = reader.Read(plan, parser.Line, previous?.File).Cursor;
        if (!Opening(reader.HeaderLines(2), out var after) || after != opened)
            throw new IOException("ShooterGame log rotated during capture.");
        seen.Save(round);
        round.SetProgress("cursor:" + launch, JsonSerializer.Serialize(new LogCursor(file, state), LogJson.Default.LogCursor));
    }
}

internal sealed record LogCursor(JsonlCursor File, ParserState State);

[JsonSerializable(typeof(LogCursor))]
internal partial class LogJson : JsonSerializerContext;
