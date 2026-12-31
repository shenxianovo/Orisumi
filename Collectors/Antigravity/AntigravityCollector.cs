using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Collectors.Antigravity;

internal sealed record SummariesState([property: JsonPropertyName("run")] long Run,
    [property: JsonPropertyName("available")] bool Available);

public static partial class AntigravityCollector
{
    internal static readonly Collector Collector = new("antigravity", typeof(AntigravityCollector).Assembly);
    private const string Summaries = "conversation_summaries.db";
    private const string Transcript = "transcript_full.jsonl";

    private static string SourceHome() =>
        Path.GetFullPath(Environment.GetEnvironmentVariable("ANTIGRAVITY_HOME") is { } path && !string.IsNullOrWhiteSpace(path)
            ? path : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity"));

    public static string Capture(string store)
    {
        using var writer = new SegmentStreamWriter(store, AntigravitySchema.Schema, Collector.Identity);
        return Capture(writer, SourceHome(), true, null, default);
    }

    internal static string Capture(SegmentStreamWriter writer, string home, bool reconcile,
        IReadOnlyCollection<string>? paths, CancellationToken stop)
    {
        var summaries = Path.Combine(home, Summaries);
        var conversations = 0;
        try
        {
            conversations = writer.Run(r => PollSummaries(r, summaries, stop), confirm: false, failureScope: "summaries");
        }
        catch (Exception error) when (error is SqliteException or IOException) { }
        var steps = writer.Run(r => ReadTranscripts(r, home, reconcile, paths, stop), failureScope: "transcripts");
        return $"Antigravity: {conversations} conversation updates, {steps} step updates in {writer.CurrentPath}";
    }

    private static long? Timestamp(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) && time.Year > 1
            ? time.ToUnixTimeMilliseconds() : null;

    private static (long? Value, bool Invalid) Killed(object value) => value switch
    {
        DBNull => (null, false),
        string text when bool.TryParse(text, out var flag) => (flag ? 1 : 0, false),
        string text when double.TryParse(text, CultureInfo.InvariantCulture, out var number) => (number == 0 ? 0 : 1, false),
        bool or double or long or int => (Convert.ToBoolean(value, CultureInfo.InvariantCulture) ? 1 : 0, false),
        _ => (null, true),
    };

    private static int PollSummaries(SegmentRound round, string path, CancellationToken stop)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        const string scope = "summaries:state";
        var state = round.GetProgress(scope) is { } saved
            ? JsonSerializer.Deserialize(saved, AntigravityJson.Default.SummariesState) : null;

        void Report(bool available, string reason)
        {
            var next = new SummariesState(round.RunId, available);
            if (state == next) return;
            round.WriteChannel(now, "summaries", available: available ? 1 : 0, mode: "poll", reason: reason);
            round.SetProgress(scope, JsonSerializer.Serialize(next, AntigravityJson.Default.SummariesState));
        }

        if (!File.Exists(path))
        {
            if (state != null) Report(false, "missing");
            return 0;
        }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5,
        }.ToString());
        db.Open();
        using var snapshot = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        using var rows = DeclaredTable.Read(command, round, "conversation_summaries", "summaries", now);
        if (rows is null) return 0;
        Report(true, state?.Available == false ? "recovered" : "initial");
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        while (rows.Read())
        {
            stop.ThrowIfCancellationRequested();
            string? Text(int index) => rows.IsDBNull(index) ? null : rows.GetString(index);
            var modified = Timestamp(Text(9));
            var (killedValue, killedInvalid) = Killed(rows.GetValue(11));
            var values = new Dictionary<string, object?>
            {
                ["parent_conversation"] = Text(1) ?? "", ["title"] = Text(2) ?? "", ["preview"] = Text(3) ?? "",
                ["workspace_uris"] = Text(4), ["agent_name"] = Text(5) ?? "",
                ["nesting_depth"] = rows.IsDBNull(6) ? null : rows.GetInt64(6), ["status"] = Text(7),
                ["step_count"] = rows.IsDBNull(8) ? null : rows.GetInt64(8), ["last_modified_at"] = modified,
                ["last_user_input_at"] = Timestamp(Text(10)), ["killed"] = killedValue,
            };
            var explicitUnknown = killedInvalid ? new[] { "killed" } : null;
            var id = rows.GetString(0);
            seenIds.Add(id);
            if (Patch(round, "conversation", id, "poll", values, modified, round.GetState("conversation", id), explicitUnknown)) count++;
        }
        foreach (var existing in round.GetStates("conversation").Keys)
        {
            if (seenIds.Contains(existing)) continue;
            round.WriteState("conversation", existing, "gone", now, "poll");
            count++;
        }
        return count;
    }

    private static bool Patch(SegmentRound round, string kind, string key, string via, Dictionary<string, object?> fields,
        long? eventAt, SegmentState? previous, IReadOnlyCollection<string>? explicitUnknown = null)
    {
        var changed = new Dictionary<string, object?>();
        var unknown = new HashSet<string>(StringComparer.Ordinal);
        if (explicitUnknown != null)
            foreach (var f in explicitUnknown)
                if (previous?.Unknown.Contains(f) != true) unknown.Add(f);
        foreach (var (field, next) in fields)
        {
            var prior = previous?.Values.GetValueOrDefault(field);
            if (next == null)
            {
                if (prior != null && previous?.Unknown.Contains(field) != true) unknown.Add(field);
            }
            else if (!(next is byte[] bytes && prior is byte[] saved ? bytes.AsSpan().SequenceEqual(saved) : Equals(prior, next)))
                changed[field] = next;
        }
        if (previous != null && changed.Count == 0 && unknown.Count == 0) return false;
        round.WriteState(kind, key, "set", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), via, changed, unknown, eventAtUtcMs: eventAt);
        return true;
    }

    public static Task Watch(string store, CancellationToken cancellation) =>
        Watch(store, cancellation, TimeSpan.FromSeconds(60));

    internal static async Task Watch(string store, CancellationToken cancellation, TimeSpan reconcileInterval)
    {
        var home = SourceHome();
        using var writer = new SegmentStreamWriter(store, AntigravitySchema.Schema, Collector.Identity);
        bool IsDatabase(string path) => Path.GetRelativePath(home, path) is Summaries or Summaries + "-wal" or Summaries + "-journal";
        string[] Parts(string path) => Path.GetRelativePath(home, path).Split(Path.DirectorySeparatorChar);
        bool IsTranscript(string path) => Parts(path) is ["brain", _, ".system_generated", "logs", Transcript];
        bool IsSource(string path) => IsDatabase(path) || Parts(path) is ["brain"] or ["brain", _] or
            ["brain", _, ".system_generated"] or ["brain", _, ".system_generated", "logs"] || IsTranscript(path);
        try
        {
            await TranscriptWatch.Run(home, cancellation, reconcileInterval, IsSource, IsTranscript, IsDatabase,
                (reconcile, paths) => Capture(writer, home, reconcile, paths, cancellation));
        }
        catch (Exception error) { writer.Stop(error); throw; }
    }
}
