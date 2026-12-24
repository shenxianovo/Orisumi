using System.Globalization;
using System.Text.RegularExpressions;

namespace Orisumi.Core;

public static class Timestamp
{
    public static bool TryParse(string value, out DateTimeOffset timestamp)
    {
        timestamp = default;
        return Regex.IsMatch(value, @"(?:Z|[+-]\d{2}:\d{2})\z") &&
            DateTimeOffset.TryParseExact(value,
                ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp);
    }
}
