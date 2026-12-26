using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using ZstdSharp;

namespace Orisumi.Collectors.Codex;

public static partial class CodexCollector
{
    private sealed class RolloutReader(SegmentRound round, string home, bool reconcile, CancellationToken stop)
    {
        private int events;
        private int usage;
        private long bytesRead;
        private readonly Dictionary<string, Dictionary<string, string>> responses = [];
        private readonly Dictionary<string, Dictionary<string, string>> threadTurnModels = [];
        private readonly long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        internal (int Events, int Usage, long BytesRead) Read(IReadOnlyCollection<string>? changedPaths)
        {
            if (changedPaths is { Count: 0 }) return (0, 0, 0);
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            if (changedPaths is not null)
            {
                var changed = new Dictionary<string, RolloutCursor>(StringComparer.Ordinal);
                foreach (var key in changedPaths.Select(CursorKey).Distinct(StringComparer.Ordinal))
                    if (round.GetProgress("cursor:" + key) is { } saved)
                        changed[key] = JsonSerializer.Deserialize(saved, CodexJson.Default.RolloutCursor)!;
                if (changedPaths.All(path => changed.TryGetValue(CursorKey(path), out var cursor) &&
                    cursor.Present && cursor.File.Path == path))
                {
                    foreach (var path in changedPaths.Order(StringComparer.Ordinal))
                    {
                        var key = CursorKey(path);
                        if (!TryRead(path, Name(path), key, changed[key])) break;
                        seenKeys.Add(key);
                    }
                    if (seenKeys.Count == changedPaths.Count) return Finish();
                }
            }

            var cursors = round.GetProgressByPrefix("cursor:").ToDictionary(pair => pair.Key["cursor:".Length..],
                pair => JsonSerializer.Deserialize(pair.Value, CodexJson.Default.RolloutCursor)!, StringComparer.Ordinal);
            var seenNames = new HashSet<string>(seenKeys.Select(BaseName), StringComparer.Ordinal);
            foreach (var path in Paths())
            {
                var name = Name(path);
                var key = CursorKey(path);
                if (!seenKeys.Contains(key) && TryRead(path, name, key, cursors.GetValueOrDefault(key)))
                {
                    seenKeys.Add(key);
                    seenNames.Add(name);
                }
            }
            foreach (var (key, cursor) in cursors)
            {
                if (!cursor.Present || seenKeys.Contains(key)) continue;
                var name = BaseName(key);
                if (!seenNames.Contains(name))
                    SourceFileState.Write(round, name, cursor.File.Path, "missing", cursor.File.Identity, cursor.File.Offset, null);
                Save(key, cursor with { Present = false });
            }
            return Finish();
        }

        private (int, int, long) Finish()
        {
            foreach (var (thread, seen) in responses)
                round.SetProgress("seen_resp:" + thread, JsonSerializer.Serialize(seen, CodexJson.Default.DictionaryStringString));
            foreach (var (thread, models) in threadTurnModels)
                round.SetProgress("turn_models:" + thread, JsonSerializer.Serialize(models, CodexJson.Default.DictionaryStringString));
            return (events, usage, bytesRead);
        }

        private IEnumerable<string> Paths()
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false };
            foreach (var directory in RolloutDirectories)
            {
                var root = Path.Combine(home, directory);
                if (!Directory.Exists(root)) continue;
                foreach (var path in Directory.EnumerateFiles(root, "rollout-*.jsonl*", options)
                    .Where(IsRollout).OrderBy(IsCompressed).ThenBy(path => path, StringComparer.Ordinal))
                    yield return path;
            }
        }

        private static string Name(string path) =>
            Path.GetFileName(path)[..^(IsCompressed(path) ? ".jsonl.zst".Length : ".jsonl".Length)];

        private static string CursorKey(string path) => IsCompressed(path) ? Name(path) + ".zst" : Name(path);
        private static string BaseName(string key) => key.EndsWith(".zst", StringComparison.Ordinal) ? key[..^4] : key;

        private bool TryRead(string path, string name, string cursorKey, RolloutCursor? previous)
        {
            stop.ThrowIfCancellationRequested();
            var archive = IsCompressed(path);
            JsonlReader reader;
            try { reader = new(path, archive ? DecodeArchive : null, trackCommittedPrefix: !archive, stop: stop); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            using (reader) ReadFile(reader, name, cursorKey, previous);
            return true;
        }

        private void ReadFile(JsonlReader reader, string name, string cursorKey, RolloutCursor? previous)
        {
            var path = reader.Path;
            var archive = IsCompressed(path);
            var plan = reader.Plan(previous?.File, reconcile, previous is not null && IsCompressed(previous.File.Path));
            var reason = archive && previous is null && round.GetProgress("cursor:" + name) is not null
                ? "archiveversion"
                : SourceFileState.Reason(plan, previous?.File, previous?.Present == true, path);
            if (plan.Change == JsonlChange.Unchanged && reason is null) return;
            if (reason != null)
                SourceFileState.Write(round, name, path, reason, reader.Identity, previous?.File.Offset, reader.Length);
            var threadId = plan.Resets ? null : previous!.ThreadId;
            var lastModel = plan.Resets ? null : previous!.LastModel;
            JsonlCursor file;
            try { file = plan.Change == JsonlChange.Unchanged ? previous!.File with { Path = path } : ReadRecords(); }
            catch (ZstdException error) { throw new InvalidDataException($"Invalid Zstandard archive: {path}", error); }
            Save(cursorKey, new(threadId, file, true, lastModel));

            JsonlCursor ReadRecords()
            {
                var plainPresent = archive && round.GetProgress("cursor:" + name) is { } plainJson &&
                    JsonSerializer.Deserialize(plainJson, CodexJson.Default.RolloutCursor)?.Present == true;
                var dedup = new FileDeduplication(round, name, plan.Resets, preserveCurrent: plainPresent);
                using var compressor = new Compressor();
                var (cursor, readBytes) = reader.Read(plan, (lineNumber, line) =>
                {
                    if (string.IsNullOrWhiteSpace(line)) return;
                    try
                    {
                        var utf8 = Encoding.UTF8.GetBytes(line);
                        var src = $"{name}:{lineNumber}";
                        var drift = new DriftProbe(round, src, scope: "rollout");
                        using var document = drift.ParseRecord(utf8);
                        var row = document.RootElement;
                        if (row.ValueKind != JsonValueKind.Object) throw new JsonException("Rollout records must be JSON objects");
                        var payload = Field(row, "payload");
                        var type = String(row, "type");
                        drift.Variant("type", type, row);
                        var kind = RecordKind(type, payload, drift);
                        var item = kind is "web_search_call" or "realtime_item" ? payload : Field(payload, "item");
                        var itemType = ItemType(item, kind, drift);
                        // Subagent rollouts can include another session's metadata after their own.
                        if (type == "session_meta" && String(payload, "id") is { Length: > 0 } id &&
                            (threadId is null || threadId == id))
                        {
                            Thread(id, name, payload);
                            threadId = id;
                        }
                        var attributedThread = String(payload, "thread_id");
                        if (threadId is null && attributedThread is { Length: > 0 })
                        {
                            // A truncated rollout continuing without a fresh session_meta can still identify its thread.
                            EnsureThread(attributedThread);
                            threadId = attributedThread;
                        }
                        if (kind is null) return;
                        if (threadId is null)
                        {
                            if (Field(payload, "thread_id").ValueKind != JsonValueKind.Null) drift.Broken("thread_id", row);
                            return;
                        }
                        var realtime = kind == "realtime_item";
                        var turnId = realtime ? null : String(payload, "turn_id");
                        if (kind == "web_search_call")
                            turnId ??= String(Field(payload, "internal_chat_message_metadata_passthrough"), "turn_id");

                        if (attributedThread is { Length: > 0 } && attributedThread != threadId) return;
                        var lifecycle = kind is "turn_started" or "turn_completed" or "turn_aborted";
                        long? start = realtime ? null : lifecycle ? Milliseconds(payload, "started_at") : Integer(payload, "started_at_ms");
                        long? end = realtime ? null : lifecycle ? Milliseconds(payload, "completed_at") : Integer(payload, "completed_at_ms");
                        if (string.IsNullOrEmpty(turnId)) turnId = null;
                        // An explicit null is the source saying there is none, as for a turn aborted before it started.
                        if (turnId is null && (lifecycle || kind == "turn_context") &&
                            Field(payload, "turn_id").ValueKind != JsonValueKind.Null)
                            drift.Broken($"{kind}.turn_id", payload);
                        var models = TurnModelsFor(threadId);
                        if (kind == "turn_context" && String(payload, "model") is { } model)
                        {
                            lastModel = model;
                            if (turnId != null) models[turnId] = model;
                        }
                        var recorded = Timestamp(row, "timestamp");
                        if (kind == "token_usage_record")
                        {
                            var responseModel = turnId == null ? lastModel : models.GetValueOrDefault(turnId);
                            WriteUsage(threadId, turnId, payload, responseModel, recorded);
                            return;
                        }
                        if (!dedup.Observe(threadId, utf8)) return;

                        var content = EventContent(kind, payload, item, itemType, drift);
                        if (turnId != null && (lifecycle || kind == "turn_context"))
                            WriteTurn(threadId, turnId, kind, content, start, end, recorded);
                        round.WriteEvent("item", now, new Dictionary<string, object?>
                        {
                            ["thread"] = threadId, ["turn_id"] = turnId, ["kind"] = kind,
                            ["item_id"] = String(item, "id"), ["item_type"] = itemType,
                            ["call_id"] = String(item, "call_id") ?? String(payload, "call_id"),
                            ["recorded_at"] = recorded, ["started_at"] = start, ["completed_at"] = end,
                            ["content"] = content, ["src"] = src,
                            ["raw_zstd"] = itemType is "UserMessage" or "AgentMessage" or "transcript_segment" ? compressor.Wrap(utf8).ToArray() : null,
                        }, eventAtUtcMs: end ?? recorded ?? start);
                        events++;
                    }
                    catch (JsonException error)
                    {
                        throw new InvalidDataException($"Invalid Codex rollout JSON: {path}:{lineNumber}", error);
                    }
                }, previous?.File);
                dedup.Save(round);
                bytesRead += readBytes;
                return cursor;
            }
        }

        private static string? RecordKind(string? type, JsonElement payload, DriftProbe drift)
        {
            switch (type)
            {
                case "session_meta":
                    drift.Fields("session_meta.payload", payload);
                    drift.Fields("session_meta.git", Field(payload, "git"));
                    drift.Fields("session_meta.thread_spawn", Field(Field(Field(payload, "source"), "subagent"), "thread_spawn"));
                    if (String(payload, "id") is not { Length: > 0 } && Field(payload, "id").ValueKind != JsonValueKind.Null)
                        drift.Broken("session_meta.id", payload);
                    return null;
                case "turn_context":
                    drift.Fields("turn_context.payload", payload);
                    return type;
                case "token_usage_record":
                    drift.Fields("token_usage_record.payload", payload);
                    if (String(payload, "response_id") is not { Length: > 0 } && Field(payload, "response_id").ValueKind != JsonValueKind.Null)
                        drift.Broken("token_usage_record.response_id", payload);
                    var usage = Field(payload, "usage");
                    if (usage.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) drift.Broken("token_usage_record.usage", payload);
                    else drift.Fields("token_usage_record.usage", usage);
                    return type;
                case "event_msg":
                    var message = String(payload, "type");
                    drift.Variant("event_msg.payload.type", message, payload);
                    return message switch
                    {
                        "task_started" => "turn_started",
                        "task_complete" => "turn_completed",
                        "turn_aborted" or "item_completed" => message,
                        _ => null,
                    };
                case "realtime_item":
                    var subType = String(payload, "type");
                    drift.Variant("realtime_item.payload.type", subType, payload);
                    if (subType == "transcript_segment")
                        drift.Variant("realtime_item.transcript_segment.role", String(payload, "role"), payload, checkFields: false, key: "role");
                    return subType is "realtime_session_started" or "transcript_segment" or "realtime_session_closed" ? type : null;
                case "response_item":
                    var response = String(payload, "type");
                    drift.Variant("response_item.payload.type", response, payload);
                    if (response != "web_search_call") return null;
                    drift.Fields("web_search_call.internal_chat_message_metadata_passthrough",
                        Field(payload, "internal_chat_message_metadata_passthrough"));
                    return response;
                default:
                    return null;
            }
        }

        private Dictionary<string, string> TurnModelsFor(string threadId)
        {
            if (threadTurnModels.TryGetValue(threadId, out var models)) return models;
            return threadTurnModels[threadId] = round.GetProgress("turn_models:" + threadId) is { } saved
                ? JsonSerializer.Deserialize(saved, CodexJson.Default.DictionaryStringString)! : [];
        }

        private void EnsureThread(string id)
        {
            if (round.GetState("thread", id) == null)
                round.WriteState("thread", id, "set", now, "replay", new Dictionary<string, object?> { ["parent_thread"] = "" });
        }

        private void WriteUsage(string threadId, string? turnId, JsonElement payload, string? model, long? recorded)
        {
            if (String(payload, "response_id") is not { Length: > 0 } responseId) return;
            if (!responses.TryGetValue(threadId, out var seen))
                responses[threadId] = seen = round.GetProgress("seen_resp:" + threadId) is { } saved
                    ? JsonSerializer.Deserialize(saved, CodexJson.Default.DictionaryStringString)! : [];
            if (seen.TryGetValue(responseId, out var previousModel) && (model == null || previousModel == model)) return;
            seen[responseId] = model ?? "";
            var tokens = Field(payload, "usage");
            round.WriteEvent("usage", now, new Dictionary<string, object?>
            {
                ["thread"] = threadId, ["turn_id"] = turnId, ["response_id"] = responseId,
                ["recorded_at"] = recorded, ["model"] = model,
                ["input_tokens"] = Integer(tokens, "input_tokens"), ["cache_read_tokens"] = Integer(tokens, "cached_input_tokens"),
                ["cache_write_tokens"] = Integer(tokens, "cache_write_input_tokens"), ["output_tokens"] = Integer(tokens, "output_tokens"),
                ["reasoning_tokens"] = Integer(tokens, "reasoning_output_tokens"), ["total_tokens"] = Integer(tokens, "total_tokens"),
            }, eventAtUtcMs: recorded);
            usage++;
        }

        private void WriteTurn(string threadId, string turnId, string kind, string? content, long? start, long? end, long? recorded)
        {
            var fields = new Dictionary<string, object?> { ["thread"] = threadId };
            if (kind == "turn_context") fields["context_json"] = content;
            else if (kind == "turn_started")
            {
                fields["started_at"] = start;
                fields["status"] = "started";
            }
            else
            {
                if (start != null && round.GetState("turn", $"{threadId}/{turnId}")?.Values.ContainsKey("started_at") != true)
                    fields["started_at"] = start;
                fields["ended_at"] = end;
                fields["status"] = kind == "turn_completed" ? "completed" : "aborted";
            }
            round.WriteState("turn", $"{threadId}/{turnId}", "set", now, "replay", fields, eventAtUtcMs: end ?? recorded ?? start);
        }

        private void Thread(string id, string rolloutId, JsonElement meta)
        {
            var git = Field(meta, "git");
            var source = Field(meta, "source");
            var spawn = Field(Field(source, "subagent"), "thread_spawn");
            var parent = String(spawn, "parent_thread_id") ?? String(meta, "forked_from_id") ?? FilenameParent(rolloutId, id);
            var fields = new Dictionary<string, object?>
            {
                ["created_at"] = Timestamp(meta, "timestamp"), ["cwd"] = String(meta, "cwd"),
                ["git_branch"] = String(git, "branch"), ["git_sha"] = String(git, "commit_hash"),
                ["git_origin_url"] = String(git, "repository_url"), ["originator"] = String(meta, "originator"),
                ["source"] = source.ValueKind == JsonValueKind.Object ? source.GetRawText() : String(meta, "source"),
                ["parent_thread"] = parent == id ? "" : parent ?? "",
            };
            var previous = round.GetState("thread", id);
            var patch = new Dictionary<string, object?>();
            foreach (var (key, value) in fields)
            {
                if (value == null) continue;
                if (previous?.Values.TryGetValue(key, out var prior) != true) patch[key] = value;
                else if (key == "parent_thread" && prior is "" && value is string { Length: > 0 }) patch[key] = value;
            }
            if (patch.Count > 0) round.WriteState("thread", id, "set", now, "replay", patch);
        }

        private static string? FilenameParent(string rollout, string threadId)
        {
            const int idLength = 36;
            if (rollout.Length < 2 * idLength + 1 || rollout[^(idLength + 1)] != '_') return null;
            var child = rollout[^idLength..];
            var parent = rollout.Substring(rollout.Length - 2 * idLength - 1, idLength);
            return child == threadId && Guid.TryParseExact(child, "D", out _) && Guid.TryParseExact(parent, "D", out _)
                ? parent : null;
        }

        private void Save(string key, RolloutCursor cursor) =>
            round.SetProgress("cursor:" + key, JsonSerializer.Serialize(cursor, CodexJson.Default.RolloutCursor));
    }

    private static Stream DecodeArchive(Stream stream) =>
        new DecompressionStream(stream, checkEndOfStream: true, leaveOpen: true);

    private static bool IsCompressed(string path) => path.EndsWith(".jsonl.zst", StringComparison.Ordinal);
    private static bool IsRollout(string path) =>
        Path.GetFileName(path).StartsWith("rollout-", StringComparison.Ordinal) &&
        (path.EndsWith(".jsonl", StringComparison.Ordinal) || IsCompressed(path));

    private static JsonElement Field(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) ? field : default;

    private static string? String(JsonElement value, string key) =>
        Field(value, key) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    private static long? Integer(JsonElement value, string key) =>
        Field(value, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var count) ? count : null;

    private static long? Milliseconds(JsonElement value, string key) => Integer(value, key) * 1000;

    private static long? Timestamp(JsonElement value, string key) =>
        DateTimeOffset.TryParse(String(value, key), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUnixTimeMilliseconds() : null;
}

internal sealed record RolloutCursor(string? ThreadId, JsonlCursor File, bool Present, string? LastModel);

[JsonSerializable(typeof(ChatGptCursor))]
[JsonSerializable(typeof(RolloutCursor))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class CodexJson : JsonSerializerContext;
