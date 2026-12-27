using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orisumi.Core;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProgramDescription(string Name, string Identity)
{
    public static Task<ProgramDescription> Read(string executable, string[] prefix, CancellationToken token) =>
        Read(executable, prefix, token, RunProcess.RunCommand);

    internal static async Task<ProgramDescription> Read(string executable, string[] prefix, CancellationToken token, CommandProcess run)
    {
        using var output = new StringWriter();
        var code = await run(executable, [.. prefix, "describe"], output, token);
        token.ThrowIfCancellationRequested();
        if (code != 0) throw new IOException($"{executable} {string.Join(' ', prefix)}: describe exited with code {code}");
        try
        {
            if (JsonSerializer.Deserialize(output.ToString(), DescriptionJson.Default.ProgramDescription)
                is { Name: "host", Identity.Length: > 0 } description)
                return description;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"{executable}: invalid program description", error);
        }
        throw new InvalidDataException($"{executable}: invalid program description");
    }

    public void Write(TextWriter output) => output.WriteLine(JsonSerializer.Serialize(this, DescriptionJson.Default.ProgramDescription));
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ProgramDescription))]
internal sealed partial class DescriptionJson : JsonSerializerContext;
