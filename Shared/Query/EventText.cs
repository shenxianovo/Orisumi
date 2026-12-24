namespace Orisumi.Query;

internal static class EventText
{
    internal static string Summary(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        if (line.Length <= 200) return line;
        var length = 0;
        var count = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (++count == 200) return length + rune.Utf16SequenceLength == line.Length ? line : line[..length] + "…";
            length += rune.Utf16SequenceLength;
        }
        return line;
    }
}
