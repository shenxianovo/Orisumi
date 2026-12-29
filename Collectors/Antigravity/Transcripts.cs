using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Schemas;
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
                // step is not carried. Keep both source components with the cursor, including incomplete pairs.
                var inputs = previous?.Inputs != null ? new Dictionary<long, StepInput>(previous.Inputs) : [];
                var file = previous?.File;
                if (plan.Change != JsonlChange.Unchanged)
                {
                    var dedup = new FileDeduplication(round, id, plan.Resets);
                    var rewriteMode = plan.Change is JsonlChange.Rewritten or JsonlChange.Replaced;
                    var finalSteps = rewriteMode ? new Dictionary<long, (byte[] Utf8, string Hash, int Line)>() : null;
                    var finalOrder = rewriteMode ? new List<long>() : null;
                    file = reader.Read(plan, (number, line) =>
                    {
                        if (string.IsNullOrWhiteSpace(line)) return;
                        var utf8 = Encoding.UTF8.GetBytes(line);
                        var hash = LineHash(utf8);
                        try
                        {
                            var drift = new DriftProbe(round, $"{id}:{number}", scope: "transcripts");
                            using var doc = drift.ParseRecord(utf8);
                            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a transcript object");
                            var fresh = dedup.Observe(utf8);
                            var row = doc.RootElement;
                            var index = StepIndex(row);
                            // Duplicate rows and intermediate revisions in a rewrite may never reach WriteStep.
                            var truncated = plan.Change == JsonlChange.Truncated;
                            var duplicate = index is long n && (truncated ? !fresh : stepHashes.GetValueOrDefault(n) == hash);
                            var inspectNow = rewriteMode || duplicate || index == null;
                            if (row.TryGetProperty("type", out var type))
                                drift.Variant("step.type", type.ValueKind == JsonValueKind.String ? type.GetString() : null,
                                    row, checkFields: inspectNow);
                            else if (inspectNow && index is long prior && CapturedStep(stepTypes.GetValueOrDefault(prior)))
                                drift.Fields("step", row);
                            if (index is not long idx)
                            {
                                if (!row.TryGetProperty("step_index", out var field) || field.ValueKind != JsonValueKind.Null)
                                    drift.Broken("step.step_index", row);
                                return;
                            }
                            if (!rewriteMode && duplicate) return;
                            var input = ReadInput(row, inputs.GetValueOrDefault(idx));
                            if (input is { } tokens) inputs[idx] = tokens;
                            if (rewriteMode)
                            {
                                if (!finalSteps!.ContainsKey(idx)) finalOrder!.Add(idx);
                                finalSteps[idx] = (utf8, hash, number);
                            }
                            else
                            {
                                var written = WriteStep(round, id, idx, row, input, compressor, stepTypes, drift);
                                if (written) changes++;
                                if (!truncated || written) stepHashes[idx] = hash;
                            }
                        }
                        catch (JsonException error) { throw new InvalidDataException($"Invalid Antigravity transcript JSON: {path}:{number}", error); }
                    }, previous?.File).Cursor;
                    if (rewriteMode)
                    {
                        foreach (var idx in finalOrder!)
                        {
                            var (utf8, hash, number) = finalSteps![idx];
                            // Earlier patches in a rewritten file can change tokens even if the last line is unchanged.
                            var input = inputs.GetValueOrDefault(idx);
                            if (stepHashes.GetValueOrDefault(idx) == hash && input == previous?.Inputs?.GetValueOrDefault(idx)) continue;
                            var drift = new DriftProbe(round, $"{id}:{number}", scope: "transcripts");
                            using var doc = drift.ParseRecord(utf8);
                            if (WriteStep(round, id, idx, doc.RootElement, input, compressor, stepTypes, drift)) changes++;
                            stepHashes[idx] = hash;
                        }
                    }
                    dedup.Save(round);
                }
                Save(id, new(file! with { Path = path }, true, stepTypes, stepHashes, inputs));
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

    private static long? Integer(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : null;

    private static long? StepIndex(JsonElement row) =>
        row.TryGetProperty("step_index", out var v) ? Integer(v) : null;

    private static bool CapturedStep(string? type) =>
        type != null && DriftSchemas.Antigravity.Match("step.type", type) is { IsIgnored: false };

    private static string LineHash(ReadOnlySpan<byte> utf8)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(utf8, digest);
        return Convert.ToHexString(digest[..8]);
    }

    private static StepInput? ReadInput(JsonElement row, StepInput? previous)
    {
        var raw = row.TryGetProperty("input_tokens", out var input);
        var cached = row.TryGetProperty("cache_read_tokens", out var cache);
        if (!raw && !cached) return null;
        return new(raw ? Integer(input) : previous?.Raw, cached ? Integer(cache) : previous?.Cache);
    }

    private static bool WriteStep(SegmentRound round, string id, long index, JsonElement row, StepInput? input, Compressor compressor,
        Dictionary<long, string> stepTypes, DriftProbe drift)
    {
        JsonElement Field(string name) => row.TryGetProperty(name, out var value) ? value : default;
        string? Text(string name) => Field(name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
        var key = id + "/" + index.ToString(CultureInfo.InvariantCulture);
        var previous = round.GetState("step", key);
        var explicitType = Field("type").ValueKind != JsonValueKind.Undefined;
        // Later status and content patches inherit the type of the initial step.
        if (!explicitType && previous is null) drift.Broken("step.type", row);
        var type = explicitType
            ? Text("type")
            : stepTypes.GetValueOrDefault(index) ?? previous?.Values.GetValueOrDefault("step_type") as string;
        if (type != null) stepTypes[index] = type;
        var dialogue = type is "USER_INPUT" or "PLANNER_RESPONSE";
        var hasContent = dialogue || type is "ERROR_MESSAGE" or "CHECKPOINT";
        var created = Timestamp(Text("created_at"));
        var fields = new Dictionary<string, object?> { ["conversation"] = id, ["step_index"] = index };
        if (input != null)
        {
            fields["input_tokens"] = checked(input.Raw + input.Cache);
            fields["cache_read_tokens"] = input.Cache;
        }
        foreach (var property in row.EnumerateObject())
        {
            switch (property.Name)
            {
                case "step_index" or "input_tokens" or "cache_read_tokens":
                    break;
                case "type":
                    fields["step_type"] = type;
                    if (!hasContent) fields["content"] = null;
                    break;
                case "source" or "status" or "model":
                    fields[property.Name] = Text(property.Name);
                    break;
                case "output_tokens":
                    fields[property.Name] = Integer(property.Value);
                    break;
                case "created_at":
                    fields["created_at"] = created;
                    break;
                case "content":
                    fields["content"] = hasContent ? Text("content") : null;
                    break;
                case "tool_calls":
                    fields["tool_calls_json"] = ToolCalls(property.Value, drift);
                    break;
                case "error":
                    fields["error"] = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(), JsonValueKind.Null => null,
                        _ => Compact(property.Value.WriteTo),
                    };
                    break;
                default:
                    if (CapturedStep(type)) drift.Field("step", property.Name, row);
                    break;
            }
        }
        if (dialogue) fields["raw_zstd"] = compressor.Wrap(TranscriptJson.WithoutThinking(row)).ToArray();
        else if (explicitType) fields["raw_zstd"] = null;
        return Patch(round, "step", key, "replay", fields, created, previous);
    }

    private static string? ToolCalls(JsonElement calls, DriftProbe drift)
    {
        if (calls.ValueKind != JsonValueKind.Array) return null;
        if (calls.GetArrayLength() == 0) return "";
        var named = false;
        var json = Compact(writer =>
        {
            writer.WriteStartArray();
            foreach (var call in calls.EnumerateArray())
            {
                var name = call.ValueKind == JsonValueKind.Object && call.TryGetProperty("name", out var field) ? field : default;
                if (name.ValueKind == JsonValueKind.Null) continue;
                if (name.ValueKind != JsonValueKind.String)
                {
                    drift.Broken("step.tool_calls.name");
                    continue;
                }
                drift.Fields("step.tool_calls", call);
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

internal sealed record StepInput(long? Raw, long? Cache);
internal sealed record TranscriptCursor(JsonlCursor File, bool Present,
    Dictionary<long, string>? StepTypes = null, Dictionary<long, string>? StepHashes = null,
    Dictionary<long, StepInput>? Inputs = null);

[JsonSerializable(typeof(TranscriptCursor))]
internal partial class AntigravityJson : JsonSerializerContext;
