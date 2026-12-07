using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using ZstdSharp;

namespace Orisumi.Collectors.Antigravity;

public static partial class AntigravityCollector
{
    private static int ReadTranscripts(SegmentRound round, string home, bool reconcile, IReadOnlyCollection<string>? paths, CancellationToken stop)
    {
        var brain = Path.Combine(home, "brain");
        var ids = new HashSet<string>();
        var changes = 0;
        var transcripts = paths ?? (Directory.Exists(brain) ? Directory.EnumerateDirectories(brain)
            .Select(dir => Path.Combine(dir, ".system_generated", "logs", Transcript)).ToArray() : []);
        using var compressor = new Compressor();
        foreach (var path in transcripts)
        {
            stop.ThrowIfCancellationRequested();
            var id = Path.GetRelativePath(brain, path).Split(Path.DirectorySeparatorChar)[0];
            JsonlReader reader;
            try { reader = new(path, trackCommittedPrefix: true, stop: stop); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            using (reader)
            {
                ids.Add(id);
                var previous = round.GetProgress("cursor:" + id) is { } saved
                    ? JsonSerializer.Deserialize(saved, AntigravityJson.Default.TranscriptCursor) : null;
                var plan = reader.Plan(previous?.File, reconcile);
                var reason = SourceFileState.Reason(plan, previous?.File, previous?.Present == true, path);
                if (plan.Change == JsonlChange.Unchanged && reason == null) continue;
                if (reason != null)
                    SourceFileState.Write(round, id, path, reason, reader.Identity, previous?.File.Offset, reader.Length);
                var stepTypes = previous?.StepTypes != null ? new Dictionary<long, string>(previous.StepTypes) : [];
                var stepHashes = previous?.StepHashes != null ? new Dictionary<long, string>(previous.StepHashes) : [];
                var file = previous?.File;
                if (plan.Change != JsonlChange.Unchanged)
                {
                    var dedup = new FileDeduplication(round, id, plan.Resets);
                    var rewriteMode = plan.Change is JsonlChange.Rewritten or JsonlChange.Replaced;
                    var finalSteps = rewriteMode ? new Dictionary<long, (byte[] Utf8, string Hash)>() : null;
                    var finalOrder = rewriteMode ? new List<long>() : null;
                    file = reader.Read(plan, (number, line) =>
                    {
                        if (string.IsNullOrWhiteSpace(line)) return;
                        var utf8 = Encoding.UTF8.GetBytes(line);
                        var hash = LineHash(utf8);
                        try
                        {
                            using var doc = JsonDocument.Parse(utf8);
                            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a transcript object");
                            var fresh = dedup.Observe(utf8);
                            if (plan.Change == JsonlChange.Truncated)
                            {
                                if (!fresh) return;
                                if (StepIndex(doc.RootElement) is long idx && WriteStep(round, id, doc.RootElement, compressor, stepTypes))
                                {
                                    stepHashes[idx] = hash;
                                    changes++;
                                }
                            }
                            else if (rewriteMode)
                            {
                                if (StepIndex(doc.RootElement) is not long idx) return;
                                if (!finalSteps!.ContainsKey(idx)) finalOrder!.Add(idx);
                                finalSteps[idx] = (utf8, hash);
                            }
                            else
                            {
                                if (StepIndex(doc.RootElement) is not long idx) return;
                                if (stepHashes.GetValueOrDefault(idx) == hash) return;
                                if (WriteStep(round, id, doc.RootElement, compressor, stepTypes)) changes++;
                                stepHashes[idx] = hash;
                            }
                        }
                        catch (JsonException error) { throw new InvalidDataException($"Invalid Antigravity transcript JSON: {path}:{number}", error); }
                    }, previous?.File).Cursor;
                    if (rewriteMode)
                    {
                        foreach (var idx in finalOrder!)
                        {
                            var (utf8, hash) = finalSteps![idx];
                            if (stepHashes.GetValueOrDefault(idx) == hash) continue;
                            using var doc = JsonDocument.Parse(utf8);
                            if (WriteStep(round, id, doc.RootElement, compressor, stepTypes)) changes++;
                            stepHashes[idx] = hash;
                        }
                    }
                    dedup.Save(round);
                }
                Save(id, new(file! with { Path = path }, true, stepTypes, stepHashes));
            }
        }
        if (paths == null)
            foreach (var (scope, json) in round.GetProgressByPrefix("cursor:"))
            {
                var id = scope["cursor:".Length..];
                if (ids.Contains(id)) continue;
                var cursor = JsonSerializer.Deserialize(json, AntigravityJson.Default.TranscriptCursor)!;
                if (!cursor.Present) continue;
                SourceFileState.Write(round, id, cursor.File.Path, "missing", cursor.File.Identity, cursor.File.Offset, null);
                Save(id, cursor with { Present = false });
            }
        return changes;

        void Save(string id, TranscriptCursor cursor) =>
            round.SetProgress("cursor:" + id, JsonSerializer.Serialize(cursor, AntigravityJson.Default.TranscriptCursor));
    }

    private static long? StepIndex(JsonElement row) =>
        row.TryGetProperty("step_index", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static string LineHash(ReadOnlySpan<byte> utf8)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(utf8, digest);
        return Convert.ToHexString(digest[..8]);
    }

    private static bool WriteStep(SegmentRound round, string id, JsonElement row, Compressor compressor, Dictionary<long, string> stepTypes)
    {
        JsonElement Field(string name) => row.TryGetProperty(name, out var value) ? value : default;
        string? Text(string name) => Field(name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
        long? Integer(string name) => Field(name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var n) ? n : null;
        if (Integer("step_index") is not long index) return false;
        var key = id + "/" + index.ToString(CultureInfo.InvariantCulture);
        var previous = round.GetState("step", key);
        var explicitType = Field("type").ValueKind != JsonValueKind.Undefined;
        var type = explicitType
            ? Text("type")
            : stepTypes.GetValueOrDefault(index) ?? previous?.Values.GetValueOrDefault("step_type") as string;
        if (type != null) stepTypes[index] = type;
        var dialogue = type is "USER_INPUT" or "PLANNER_RESPONSE";
        var hasContent = dialogue || type is "ERROR_MESSAGE" or "CHECKPOINT";
        var created = Timestamp(Text("created_at"));
        var fields = new Dictionary<string, object?> { ["conversation"] = id, ["step_index"] = index };
        foreach (var property in row.EnumerateObject())
        {
            switch (property.Name)
            {
                case "type":
                    fields["step_type"] = type;
                    if (!hasContent) fields["content"] = null;
                    break;
                case "source" or "status" or "model":
                    fields[property.Name] = Text(property.Name);
                    break;
                case "input_tokens" or "cache_read_tokens" or "output_tokens":
                    fields[property.Name] = Integer(property.Name);
                    break;
                case "created_at":
                    fields["created_at"] = created;
                    break;
                case "content":
                    fields["content"] = hasContent ? Text("content") : null;
                    break;
                case "tool_calls":
                    fields["tool_calls_json"] = ToolCalls(property.Value);
                    break;
                case "error":
                    fields["error"] = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(), JsonValueKind.Null => null,
                        _ => Compact(property.Value.WriteTo),
                    };
                    break;
            }
        }
        if (dialogue) fields["raw_zstd"] = compressor.Wrap(TranscriptJson.WithoutThinking(row)).ToArray();
        else if (explicitType) fields["raw_zstd"] = null;
        return Patch(round, "step", key, "replay", fields, created, previous);
    }

    private static string? ToolCalls(JsonElement calls)
    {
        if (calls.ValueKind != JsonValueKind.Array) return null;
        if (calls.GetArrayLength() == 0) return "";
        var named = false;
        var json = Compact(writer =>
        {
            writer.WriteStartArray();
            foreach (var call in calls.EnumerateArray())
            {
                if (call.ValueKind != JsonValueKind.Object || !call.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) continue;
                named = true;
                writer.WriteStartObject();
                writer.WriteString("name", name.GetString());
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        });
        return named ? json : "";
    }

    private static string Compact(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, TranscriptJson.Options)) write(writer);
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }
}

internal sealed record TranscriptCursor(JsonlCursor File, bool Present,
    Dictionary<long, string>? StepTypes = null, Dictionary<long, string>? StepHashes = null);

[JsonSerializable(typeof(TranscriptCursor))]
internal partial class AntigravityJson : JsonSerializerContext;
