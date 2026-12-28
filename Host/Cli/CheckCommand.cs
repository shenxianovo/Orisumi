using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Segments;

namespace Orisumi.Cli;

internal static partial class CheckCommand
{
    private sealed record CheckOutput(bool Valid, string Path, SegmentOutput? Segment, IReadOnlyList<string> Errors);
    private sealed record SegmentOutput(string Category, string Stream, string Source, int SegmentNo, int Revision,
        string SchemaHash, long? SealedAt, long? SeqMin, long? SeqMax);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
    [JsonSerializable(typeof(CheckOutput))]
    private sealed partial class CheckJson : JsonSerializerContext;

    internal static Command Create(TextWriter output)
    {
        var path = new Argument<string>("path");
        var json = new Option<bool>("--json");
        var segment = new Command("segment", "校验一个 SQLite 段文件的结构与数据。") { path, json };
        segment.SetAction(result =>
        {
            var check = SegmentChecker.Check(result.GetRequiredValue(path));
            if (result.GetValue(json))
            {
                var info = check.Segment is { } s ? new SegmentOutput(s.Category, s.StreamId, s.Source, s.SegmentNo,
                    s.Revision, s.SchemaHash, s.SealedAt, s.SeqMin, s.SeqMax) : null;
                output.WriteLine(JsonSerializer.Serialize(new CheckOutput(check.Valid, check.Path, info, check.Errors), CheckJson.Default.CheckOutput));
            }
            else if (check.Valid) output.WriteLine($"OK {check.Path} {check.Segment!.Category}/{check.Segment.Source} {check.Segment.StreamId}");
            else foreach (var error in check.Errors) output.WriteLine($"{check.Path}: {error}");
            return check.Valid ? 0 : 1;
        });
        return new Command("check", "校验 Orisumi 数据。") { segment };
    }
}
