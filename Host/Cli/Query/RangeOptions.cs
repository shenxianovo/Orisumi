using System.CommandLine;

namespace Orisumi.Cli;

internal static class RangeOptions
{
    internal static Option<string?> FromOption() => new("--from") { Description = "起始日期或带时区偏移的 ISO 8601 时刻（含），默认今天。" };
    internal static Option<string?> ToOption() => new("--to") { Description = "结束日期（含）或带时区偏移的 ISO 8601 时刻（不含），默认今天。" };
    internal static Option<string?> ZoneOption() => new("--time-zone") { Description = "查询所用的 IANA 时区，默认本机时区。" };
}
