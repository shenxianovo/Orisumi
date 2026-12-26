using System.CommandLine;
using System.CommandLine.Invocation;
using System.ComponentModel;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Core;

namespace Orisumi.Capture.Hosting;

public static class CollectorCommand
{
    public static Option<string?> StoreOption() => new("--store")
    {
        Description = "采集存储目录，默认使用程序所属的实例。",
        Recursive = true,
    };

    public static RootCommand Create(Collector collector, string description, Option<string?> store, string[] arguments)
    {
        var describe = new Command("describe", "输出采集器构建标识与启动参数。");
        describe.SetAction(_ => new ProgramDescription(collector.Source, collector.Identity, arguments).Write(Console.Out));
        var root = new RootCommand(description) { store, describe };
        root.HelpName = "orisumi-" + collector.Source;
        root.Options.OfType<VersionOption>().Single().Action = new ShowVersion(AppContext.BaseDirectory, collector.Identity, Console.Out);
        return root;
    }

    public static async Task<int> Run(RootCommand root, string[] arguments)
    {
        RedirectedOutput.UseUtf8();
        try
        {
            var parsed = root.Parse(arguments);
            if (parsed.Action is ParseErrorAction)
            {
                foreach (var error in parsed.Errors)
                    Console.Error.WriteLine(error.Message);
                return 2;
            }
            return await parsed.InvokeAsync(new InvocationConfiguration
            {
                EnableDefaultExceptionHandler = false,
                ProcessTerminationTimeout = TimeSpan.FromSeconds(10),
            });
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException or Win32Exception or SqliteException)
        {
            Console.Error.WriteLine($"{root.HelpName}: {error.Message}");
            return error is ArgumentException ? 2 : 1;
        }
    }
}

// Installed programs and unpacked archives have the same layout. An unchanged binary can span several releases.
internal sealed class ShowVersion(string directory, string identity, TextWriter output) : SynchronousCommandLineAction
{
    internal static string Display(ReleaseManifest? manifest, string build) =>
        manifest?.DisplayVersion() ?? (build == "dev" ? "dev" : $"dev · {build[..Math.Min(8, build.Length)]}");

    public override int Invoke(ParseResult parseResult)
    {
        for (var dir = new DirectoryInfo(directory); dir?.Parent is { } parent; dir = parent)
        {
            if (dir.Name is not ("host" or "collectors")) continue;
            var path = Path.Combine(parent.FullName, ReleaseManifest.FileName);
            if (!File.Exists(path)) continue;
            output.WriteLine(ReleaseManifest.Read(path).DisplayVersion());
            return 0;
        }
        output.WriteLine(Display(null, identity));
        return 0;
    }
}
