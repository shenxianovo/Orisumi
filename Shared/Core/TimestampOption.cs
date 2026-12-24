using System.CommandLine;

namespace Orisumi.Core;

internal static class TimestampOption
{
    internal static Option<DateTimeOffset> Create(string name, string description) => new(name)
    {
        Description = description,
        Required = true,
        CustomParser = result =>
        {
            var value = result.Tokens.Single().Value;
            if (Timestamp.TryParse(value, out var timestamp))
                return timestamp;
            result.AddError($"{name} 必须是带 Z 或 UTC 偏移的 ISO 8601 时间。");
            return default;
        },
    };
}
