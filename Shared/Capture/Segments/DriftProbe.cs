using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Schemas;

namespace Orisumi.Capture.Segments;

// Inspect only objects explicitly selected by a parser. Never descend into property values.
public sealed class DriftProbe(SegmentRound round, string at, string? scope = null, long? observedAt = null)
{
    private readonly DriftPolicy? policy = DriftSchemas.For(round.Source);

    public static bool IsName([NotNullWhen(true)] string? value) => value is { Length: > 0 and <= 80 } &&
        (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    // JsonDocument defers decoding. Even TryGetProperty("type") can throw on an unrelated
    // escaped key. Only replace undecodable names in the parsing copy, never in the source bytes.
    public JsonDocument ParseRecord(byte[] utf8)
    {
        if (utf8.AsSpan().IndexOf("\\ud"u8) < 0 && utf8.AsSpan().IndexOf("\\uD"u8) < 0) return JsonDocument.Parse(utf8);
        byte[]? copy = null;
        var reader = new Utf8JsonReader(utf8);
        var discriminator = false;
        while (reader.Read())
        {
            var key = reader.TokenType == JsonTokenType.PropertyName;
            var inspect = key || (discriminator && reader.TokenType == JsonTokenType.String && reader.ValueIsEscaped);
            discriminator = false;
            if (!inspect) continue;
            try
            {
                if (key) discriminator = reader.ValueTextEquals("type"u8) || reader.ValueTextEquals("subtype"u8) || reader.ValueTextEquals("kind"u8);
                if (reader.ValueIsEscaped) _ = reader.GetString();
            }
            catch (InvalidOperationException)
            {
                Broken("undecodable_key");
                copy ??= utf8.ToArray();
                var token = copy.AsSpan((int)reader.TokenStartIndex, reader.ValueSpan.Length + 2);
                token.Fill((byte)' ');
                (key ? "\"\""u8 : "null"u8).CopyTo(token);
            }
        }
        return JsonDocument.Parse(copy ?? utf8);
    }

    public Variant? Variant(string path, string? value, JsonElement row = default, bool checkFields = true, string key = "type")
    {
        if (policy is not DriftPolicy.Declared schema) return null;
        if (!IsName(value))
        {
            if (value is null && row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) &&
                field.ValueKind == JsonValueKind.Null) return null;
            Broken(path, row);
            return null;
        }
        var variant = schema.Match(path, value);
        if (variant is null) Report("unknown_variant", path, value, row);
        else if (checkFields && !variant.IsIgnored) Fields(variant.ObjectPath, row);
        return variant;
    }

    public void Fields(string path, JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object || policy is not DriftPolicy.Declared schema || !schema.ChecksFields(path)) return;
        foreach (var property in row.EnumerateObject())
            if (Key(property) is { } key) Field(path, key, row);
    }

    internal string? Key(JsonProperty property)
    {
        try { return property.Name; }
        catch (InvalidOperationException) { Broken("undecodable_key"); return null; }
    }

    public void Field(string path, string key, JsonElement row = default)
    {
        if (IsName(key) && policy is DriftPolicy.Declared schema && !schema.Knows(path, key)) Report("unknown_field", path, key, row);
    }

    public void Broken(string path, JsonElement row = default, string? value = null)
    {
        if (policy is DriftPolicy.Declared or DriftPolicy.BreakingOnly) Report("schema_broken", path, IsName(value) ? value : null, row);
    }

    private void Report(string evidence, string path, string? value, JsonElement row)
    {
        path = Label(path);
        if (value != null) value = Label(value);
        var fp = evidence switch
        {
            "unknown_variant" => $"{round.Source}:variant:{path}={value}",
            "unknown_field" => $"{round.Source}:field:{path}.{value}",
            _ => $"{round.Source}:broken:{path}" + (value == null ? "" : "=" + value)
        };
        if (!round.FirstDiagnostic(fp)) return;
        var time = observedAt ?? round.Clock();
        var detail = new DriftDetail(fp, path, value, [], Label(at, 120));
        round.WriteCoverage(scope ?? round.Source, "drift", time, time, evidence, detail.Encode(row, this));
    }

    // Bound even adversarial labels before duplicating them in fp. Distinct long names keep distinct fingerprints.
    private static string Label(string value, int limit = 72) => value.Length <= limit && JsonEncodedText.Encode(value).EncodedUtf8Bytes.Length <= limit
        ? value : "#" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 12));
}

internal sealed record DriftDetail(string Fp, string Path, string? Value, Dictionary<string, string> Shape, string At)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Resolved { get; init; }

    internal string Encode(JsonElement row, DriftProbe probe)
    {
        const int limit = 512;
        var size = JsonSerializer.SerializeToUtf8Bytes(this, DriftJson.Default.DriftDetail).Length;
        if (row.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in row.EnumerateObject())
            {
                var type = property.Value.ValueKind switch
                {
                    JsonValueKind.String => "str",
                    JsonValueKind.Number => "num",
                    JsonValueKind.True or JsonValueKind.False => "bool",
                    JsonValueKind.Object => "obj",
                    JsonValueKind.Array => "arr",
                    _ => "null"
                };
                var key = probe.Key(property);
                if (!DriftProbe.IsName(key)) continue;
                size += key.Length + type.Length + (Shape.Count == 0 ? 5 : 6);
                if (size > limit) break;
                Shape[key] = type;
            }
        }
        return JsonSerializer.Serialize(this, DriftJson.Default.DriftDetail);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(DriftDetail))]
internal partial class DriftJson : JsonSerializerContext;
