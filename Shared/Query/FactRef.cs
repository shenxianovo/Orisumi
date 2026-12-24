using System.Globalization;
using System.Text;
using Orisumi.Core;

namespace Orisumi.Query;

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
