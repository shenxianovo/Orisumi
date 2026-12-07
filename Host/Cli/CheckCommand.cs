using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Segments;

namespace Orisumi.Cli;

internal static class CheckCommand
{
    internal static Command Create(TextWriter output)
    {
        var path = new Argument<string>("path");
        var json = new Option<bool>("--json");
        var segment = new Command("segment", "校验一个 SQLite 段文件的结构与数据。") { path, json };
        segment.SetAction(result =>
        {
            var check = SegmentChecker.Check(result.GetRequiredValue(path));
            if (result.GetValue(json)) output.WriteLine(JsonSerializer.Serialize(check, CheckJson.Default.SegmentCheckResult));
            else if (check.Valid) output.WriteLine($"OK {check.Path} {check.Segment!.Category}/{check.Segment.Source} {check.Segment.StreamId}");
            else foreach (var error in check.Errors) output.WriteLine($"{check.Path}: {error}");
            return check.Valid ? 0 : 1;
        });
        return new Command("check", "校验 Orisumi 数据。") { segment };
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(SegmentCheckResult))]
internal sealed partial class CheckJson : JsonSerializerContext;
