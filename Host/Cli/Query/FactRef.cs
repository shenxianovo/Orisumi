using System.Globalization;
using System.Text;
using System.Text.Json;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Cli;

internal sealed record FactRef(string Source, string Stream, long Seq)
{
    internal static FactRef? Parse(string value) =>
        value.Split('/') is [var source, var stream, var number] && Instance.IsName(source) && Store.IsStreamId(stream)
        && long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var seq) && seq > 0
            ? new(source, stream, seq) : null;

    public override string ToString() => FormattableString.Invariant($"{Source}/{Stream}/{Seq}");
}

internal static class RawJson
{
    internal static string Read(byte[] compressed)
    {
        using var decoder = new ZstdSharp.Decompressor();
        return Encoding.UTF8.GetString(decoder.Unwrap(compressed));
    }
}

internal static class JsonLine
{
    internal static void Write(TextWriter output, Action<Utf8JsonWriter> fields)
    {
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes, TranscriptJson.Options))
        {
            json.WriteStartObject();
            fields(json);
            json.WriteEndObject();
        }
        output.WriteLine(Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length));
    }

    internal static void JsonOrText(Utf8JsonWriter json, string value)
    {
        try
        {
            using var doc = JsonDocument.Parse(value);
            doc.RootElement.WriteTo(json);
        }
        catch (JsonException) { json.WriteStringValue(value); }
    }
}
