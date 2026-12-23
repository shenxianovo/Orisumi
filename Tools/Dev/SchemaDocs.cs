using System.CommandLine;
using System.Text.Encodings.Web;
using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;

namespace Orisumi.Dev;

internal static class SchemaDocs
{
    internal static Command Create()
    {
        var check = new Option<bool>("--check") { Description = "只检查已导出的字段表是否与声明一致。" };
        var command = new Command("schema", "从分段声明导出文档站字段表。") { check };
        command.SetAction(result =>
        {
            var path = Path.Combine(Repository.Require(), DevCommand.DocsDirectory, "lib", "schemas.json");
            var data = new
            {
                SegmentDescriptions.Columns,
                Shared = SegmentDescriptions.Tables,
                SegmentDescriptions.SharedFields,
                Sources = DeclaredSchemas.All.ToDictionary(s => s.Source, s => s.Kinds.Select(k => new
                {
                    k.Name, Shape = k.ShapeText, k.KeyMeaning, k.Description, k.Limitations, k.Fields
                }))
            };
            var json = JsonSerializer.Serialize(data, new JsonSerializerOptions
            {
                WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }).ReplaceLineEndings("\n") + "\n";
            if (!result.GetValue(check)) File.WriteAllText(path, json);
            else if (!File.Exists(path) || File.ReadAllText(path).ReplaceLineEndings("\n") != json)
            {
                Console.Error.WriteLine("字段表与 C# 声明不一致，请运行 orisumi-dev dev docs schema。");
                return 1;
            }
            return 0;
        });
        return command;
    }
}
