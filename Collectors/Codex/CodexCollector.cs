using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;

namespace Orisumi.Collectors.Codex;

public static partial class CodexCollector
{
    private const string Source = "codex";
    internal static readonly Collector Collector = new(Source, typeof(CodexCollector).Assembly);
    private static readonly string[] RolloutDirectories = ["sessions", "archived_sessions"];

    // One capture round, for tests; the resident Watch holds the writer for its lifetime.
    public static string Capture(string store)
    {
        using var writer = new SegmentStreamWriter(store, CodexSchema.Schema, Collector.Identity);
        var source = SourceHome();
        var result = Capture(writer, source, reconcile: true);
        using var chat = new ChatGptReader(store, source);
        chat.Capture(default);
        return result;
    }

    internal static string Capture(SegmentStreamWriter writer, string codexHome, bool reconcile, CancellationToken stop = default, IReadOnlyCollection<string>? paths = null)
    {
        var state = Path.Combine(codexHome, "state_5.sqlite");
        (int events, int usage, long bytesRead) result = default;
        Exception? rolloutFailure = null;
        try
        {
            result = writer.Run(round =>
                new RolloutReader(round, codexHome, reconcile, stop).Read(paths), failureScope: "rollout");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {
            rolloutFailure = error;
        }
        stop.ThrowIfCancellationRequested();
        try
        {
            writer.Run(round =>
            {
                CaptureCurrent(round, state, stop);
                return 0;
            }, confirm: false, failureScope: "current_state");
        }
        catch (Exception error) when (error is SqliteException or IOException) { }
        if (rolloutFailure != null) ExceptionDispatchInfo.Capture(rolloutFailure).Throw();
        return $"Codex: {result.events} rollout events, {result.usage} usage events, {result.bytesRead} rollout bytes read in {writer.CurrentPath}";
    }

    private static void CaptureCurrent(SegmentRound round, string path, CancellationToken stop)
    {
        var threads = round.GetStates("thread");
        var present = new HashSet<string>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (File.Exists(path))
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5,
            }.ToString());
            db.Open();
            using var snapshot = db.BeginTransaction(deferred: true);
            using var command = db.CreateCommand();
            using var rows = DeclaredTable.Read(command, round, "threads", "current_state", now);
            if (rows is null) return;
            while (rows.Read())
            {
                stop.ThrowIfCancellationRequested();
                var id = rows.GetString(0);
                if (!threads.TryGetValue(id, out var previous)) continue;
                present.Add(id);
                var values = new Dictionary<string, object?>
                {
                    ["name"] = rows.IsDBNull(1) ? "" : rows.GetString(1),
                    ["archived"] = rows.IsDBNull(2) ? null : rows.GetInt64(2),
                    ["pinned"] = rows.IsDBNull(3) ? null : rows.GetInt64(3),
                };
                var patch = values.Where(p => p.Value != null && !Equals(p.Value, previous.Values.GetValueOrDefault(p.Key))).ToDictionary();
                var unknown = values.Where(p => p.Value == null && previous.Values.ContainsKey(p.Key)).Select(p => p.Key).ToArray();
                if (patch.Count > 0 || unknown.Length > 0) round.WriteState("thread", id, "set", now, "poll", patch, unknown);
            }
        }
        else if (Path.GetDirectoryName(path) is { } home && Directory.Exists(home) && Directory.EnumerateFiles(home, "state_*.sqlite").Any())
        {
            new DriftProbe(round, "state_db", scope: "current_state").Broken("state_db");
        }
        foreach (var (id, previous) in threads)
        {
            stop.ThrowIfCancellationRequested();
            if (present.Contains(id)) continue;
            var unknown = previous.Values.Keys.Where(k => k is "name" or "archived" or "pinned").ToArray();
            if (unknown.Length > 0) round.WriteState("thread", id, "set", now, "poll", unknownFields: unknown);
        }
    }

    private static string SourceHome()
    {
        var configured = Environment.GetEnvironmentVariable("CODEX_HOME");
        return Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex") : configured);
    }
}
