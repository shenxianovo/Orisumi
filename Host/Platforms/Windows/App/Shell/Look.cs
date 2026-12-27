using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orisumi.App;

/// The paints the shells of every platform share (Host/Shell/look.json).
internal sealed class Look
{
    public SourcePaint[] Sources { get; init; } = [];
    public Paint Now { get; init; }
    public Paint InkOnPaint { get; init; }
    public Paint Other { get; init; }
    public Side Dark { get; init; } = null!;
    public Side Light { get; init; } = null!;

    internal static Look Open(string directory)
    {
        using var file = File.OpenRead(Path.Combine(directory, "look.json"));
        return JsonSerializer.Deserialize(file, ShellJson.Default.Look) ?? throw new JsonException("Empty look.json.");
    }

    internal Paint Of(string source) => Array.Find(Sources, one => one.Name == source)?.Paint ?? Other;

    /// The order sources stand in: the computer first, then what the person works with.
    internal int Order(string source) => Array.FindIndex(Sources, one => one.Name == source) is >= 0 and var index ? index : Sources.Length;

    internal sealed record SourcePaint(string Name, Paint Paint);
    internal sealed record Side(Paint Ink, Paint Paper, Paint Muted, Paint Far, Paint Near, Paint Speck, Paint Belt, Paint Line, Paint Edge);
}

/// `#rrggbb` or `#rrggbbaa`.
[JsonConverter(typeof(Reader))]
internal readonly record struct Paint(float Red, float Green, float Blue, float Alpha = 1)
{
    internal static readonly Paint White = new(1, 1, 1), Black = new(0, 0, 0);
    /// What the far side of a box turns towards.
    internal static readonly Paint Shade = new(0x1a / 255f, 0x1d / 255f, 0x22 / 255f);

    internal bool Bright => Red * 0.3f + Green * 0.59f + Blue * 0.11f > 0.62f;
    internal Paint Mixed(Paint other, float share) =>
        new(Red + (other.Red - Red) * share, Green + (other.Green - Green) * share, Blue + (other.Blue - Blue) * share);
    internal Paint Faded(float strength) => this with { Alpha = Alpha * strength };

    internal static Paint Parse(string text)
    {
        if (text.Length is not (7 or 9) || text[0] != '#' || !uint.TryParse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            throw new JsonException($"Not a paint: {text}");
        if (text.Length == 7) value = value << 8 | 0xff;
        float Part(int shift) => (value >> shift & 0xff) / 255f;
        return new(Part(24), Part(16), Part(8), Part(0));
    }

    internal sealed class Reader : JsonConverter<Paint>
    {
        public override Paint Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => Parse(reader.GetString() ?? "");
        public override void Write(Utf8JsonWriter writer, Paint value, JsonSerializerOptions options) => throw new NotSupportedException();
    }
}
