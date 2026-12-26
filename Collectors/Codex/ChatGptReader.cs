using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using ZstdSharp;

namespace Orisumi.Collectors.Codex;

internal sealed record ChatGptCursor(string Body, long? Updated, string? Parent, string? Previous);

internal sealed partial class ChatGptReader(string store, string home) : IDisposable
{
    private SegmentStreamWriter? writer;
    private Dictionary<string, string> scanned = [];

    public void Dispose()
    {
        try { writer?.Dispose(); }
        catch (Exception e) { Console.Error.WriteLine($"ChatGPT stream close failed ({e.GetType().Name})"); }
    }

    internal void Capture(CancellationToken stop)
    {
        var db = Path.Combine(home, "sqlite", "codex.db");
        var cache = ChatGptCache.DirectoryFor(home);
        var catalogExists = File.Exists(db);
        var cacheExists = Directory.Exists(cache);
        if (!catalogExists && !cacheExists) return;
        try
        {
            writer ??= new SegmentStreamWriter(store, ChatGptSchema.Schema, CodexCollector.Collector.Identity);
            if (catalogExists)
            {
                try { writer.Run(round => Catalog(round, db, stop), failureScope: "catalog"); }
                catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException) { }
            }
            if (cacheExists)
                scanned = writer.Run(round => Scan(round, cache, stop), failureScope: "cache");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            // A secondary stream must not take rollout capture down. Run records failed rounds in its own coverage.
            Console.Error.WriteLine($"ChatGPT capture failed ({e.GetType().Name})");
        }
    }

    private static int Catalog(SegmentRound round, string path, CancellationToken stop)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2,
        }.ToString());
        db.Open();
        using var snapshot = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        using var rows = DeclaredTable.Read(command, round, "local_thread_catalog", "catalog", now);
        if (rows == null) return 0;
        while (rows.Read())
        {
            stop.ThrowIfCancellationRequested();
            if (rows.IsDBNull(4) || rows.GetString(4) != "chatgpt" || rows.IsDBNull(0)) continue;
            var id = rows.GetString(0);
            if (!Guid.TryParseExact(id, "D", out _)) continue;
            long? Time(int i) => rows.IsDBNull(i) ? null : Milliseconds(rows.GetDouble(i));
            Patch(round, "conversation", id, now, new()
            {
                ["title"] = rows.IsDBNull(1) ? null : rows.GetString(1).TrimEnd(), ["created_at"] = Time(2),
                ["updated_at"] = Time(3), ["origin"] = rows.IsDBNull(5) ? null : rows.GetString(5),
            });
        }
        return 0;
    }

    private Dictionary<string, string> Scan(SegmentRound round, string directory, CancellationToken stop)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var next = new Dictionary<string, string>();
        var known = round.GetProgressByPrefix("cache:");
        using var compressor = new Compressor();
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*_0").OrderBy(f => f.LastWriteTimeUtc))
        {
            stop.ThrowIfCancellationRequested();
            var scope = "cache:" + file.Name;
            var stamp = $"[{file.LastWriteTimeUtc.Ticks},{file.Length}]";
            if (scanned.GetValueOrDefault(file.Name) == stamp || known.GetValueOrDefault(scope) == stamp)
            {
                next[file.Name] = stamp;
                continue;
            }
            var probe = new DriftProbe(round, file.Name, "cache", now);
            try
            {
                if (ChatGptCache.Read(file.FullName) is { } response)
                {
                    using var document = probe.ParseRecord(response.Body);
                    var root = document.RootElement;
                    if (response.Id == null)
                    {
                        var items = Field(root, "items");
                        if (items.ValueKind != JsonValueKind.Array) { probe.Broken("items", root); continue; }
                        foreach (var item in items.EnumerateArray())
                            if (Flag(item, "is_temporary_chat") != 1 && Text(item, "id") is { } id && Guid.TryParseExact(id, "D", out _))
                                Patch(round, "conversation", id, now, Summary(item));
                    }
                    else if ((Text(root, "conversation_id") ?? Text(root, "id")) == response.Id)
                    {
                        if (Flag(root, "is_temporary_chat") != 1) Detail(round, probe, compressor, now, response.Id, root);
                    }
                    else { probe.Broken("conversation_id", root); continue; }
                    round.SetProgress(scope, stamp);
                }
                next[file.Name] = stamp;
            }
            catch (FileNotFoundException) { } // Eviction during enumeration.
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException or ZstdException or UnauthorizedAccessException)
            {
                if (e is InvalidDataException or JsonException or ZstdException) next[file.Name] = stamp;
                round.WriteCoverage("cache", "read", now, now, "read_failed", $"{file.Name}: {e.GetType().Name}");
            }
        }
        return next;
    }

    private static Dictionary<string, object?> Summary(JsonElement root) => new()
    {
        ["title"] = Text(root, "title")?.TrimEnd(), ["created_at"] = Time(root, "create_time"),
        ["updated_at"] = Time(root, "update_time"), ["archived"] = Flag(root, "is_archived"),
        ["origin"] = Text(root, "conversation_origin"),
    };

    private static void Patch(SegmentRound round, string kind, string key, long now,
        Dictionary<string, object?> values, bool older = false)
    {
        var prior = round.GetState(kind, key)?.Values;
        var updated = values.GetValueOrDefault("updated_at") as long?;
        var stale = prior?.GetValueOrDefault("updated_at") is long last &&
            (updated is long time ? time < last : kind == "conversation");
        var patch = new Dictionary<string, object?>();
        foreach (var (name, value) in values)
        {
            if (value == null) continue;
            if (prior?.GetValueOrDefault(name) is { } before)
            {
                // Detail snapshots have their own clock: the catalog may know a newer title but no messages.
                if (name == "created_at" || older || stale && name is not ("current_message" or "current_node" or "detail_at" or "has_previous_page" or "has_next_page")) continue;
                if (Equals(value, before) || value is byte[] data && before is byte[] bytes && data.AsSpan().SequenceEqual(bytes)) continue;
            }
            patch[name] = value;
        }
        if (patch.Count == 0) return;
        if (kind == "message")
        {
            // Only the body fingerprint and links cross rollover. A previously unseen link can arrive
            // in an old tree, even though the body in that tree is no longer current.
            var cursor = "message:" + key;
            var saved = round.GetProgress(cursor) is { } json
                ? JsonSerializer.Deserialize(json, CodexJson.Default.ChatGptCursor) : null;
            var body = Convert.ToHexStringLower(SHA256.HashData((byte[])values["raw_zstd"]!).AsSpan(0, 16));
            if (saved != null)
            {
                var outdated = older || updated < saved.Updated;
                if (outdated || saved.Body == body)
                {
                    patch = patch.Where(p => p.Key is "parent_id" or "previous_message").ToDictionary();
                    body = saved.Body;
                    updated = saved.Updated;
                }
                if (saved.Parent != null && (outdated || Equals(saved.Parent, values["parent_id"]))) patch.Remove("parent_id");
                if (saved.Previous != null && (outdated || Equals(saved.Previous, values["previous_message"]))) patch.Remove("previous_message");
                if (patch.Count == 0) return;
            }
            var next = new ChatGptCursor(body, updated ?? saved?.Updated,
                patch.GetValueOrDefault("parent_id") as string ?? saved?.Parent,
                patch.GetValueOrDefault("previous_message") as string ?? saved?.Previous);
            round.SetProgress(cursor, JsonSerializer.Serialize(next, CodexJson.Default.ChatGptCursor));
        }
        round.WriteState(kind, key, "set", now, "poll", patch, eventAtUtcMs: values.GetValueOrDefault("created_at") as long?);
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement obj, string name) => MessageParts.String(obj, name);

    private static long? Flag(JsonElement obj, string name) => Field(obj, name).ValueKind switch
    {
        JsonValueKind.True => 1, JsonValueKind.False => 0, _ => null
    };

    private static long? Milliseconds(double seconds) =>
        seconds is >= 0 and < 253402300800 ? (long)Math.Round(seconds * 1000) : null;

    private static long? Time(JsonElement obj, string name)
    {
        var field = Field(obj, name);
        if (field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out var value)) return Milliseconds(value);
        return DateTimeOffset.TryParse(Text(obj, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUnixTimeMilliseconds() : null;
    }
}
