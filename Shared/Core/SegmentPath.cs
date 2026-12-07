using System.Globalization;

namespace Orisumi.Core;

public readonly record struct SegmentFileName
{
    public int SegmentNo { get; }
    public DateOnly Month { get; }
    public int Revision { get; }

    public SegmentFileName(int segmentNo, DateOnly month, int revision = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(segmentNo, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(segmentNo, 999999);
        ArgumentOutOfRangeException.ThrowIfLessThan(revision, 1);
        SegmentNo = segmentNo;
        Month = new(month.Year, month.Month, 1);
        Revision = revision;
    }

    public override string ToString() => FormattableString.Invariant($"{SegmentNo:D6}-{Month:yyyy-MM}.r{Revision}.sqlite");

    public static SegmentFileName? Parse(string name)
    {
        if (name.Length < 24 || name[6] != '-' || !name.AsSpan(14).StartsWith(".r", StringComparison.Ordinal) ||
            !name.EndsWith(".sqlite", StringComparison.Ordinal) ||
            !int.TryParse(name.AsSpan(0, 6), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1 ||
            !DateOnly.TryParseExact(name.AsSpan(7, 7), "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month) ||
            !int.TryParse(name.AsSpan(16, name.Length - 23), NumberStyles.None, CultureInfo.InvariantCulture, out var revision) || revision < 1)
            return null;
        var result = new SegmentFileName(number, month, revision);
        return result.ToString() == name ? result : null;
    }
}
