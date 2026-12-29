using System.Runtime.InteropServices;
using System.CommandLine;
using System.ComponentModel;
using System.Text.Json;
using Orisumi.Core;
using Orisumi.Dev;

try
{
    if (await SourceLauncher.TryRun(args) is int launched) return launched;

    if (args is ["--version"])
    {
        var source = await ReleaseBuild.Source(Repository.Require(), default);
        Console.WriteLine($"dev · {source.Commit[..8]}{(source.Clean ? "" : "*")}");
        return 0;
    }

    // The device ends local option parsing, including for --help and response files.
    if (args is ["on", .. var rest])
        return await RunProcess.WithCancellation(token => OnCommand.Run(rest, Console.Out, token));

    var dev = DevCommand.Create();
    dev.Add(MigrateV8Command.Create());
    var root = new RootCommand("Orisumi · 开发与部署")
    {
        dev, CheckCommand.Create(),
        new Command("on", OnCommand.Description),
    };
    DevPlatform.AddCommands(root);
    root.HelpName = "orisumi-dev";

    var command = args.Length > 0 ? args[0] : null;
    if (command is not (null or "-h" or "-?" or "--help" or "--version") &&
        !root.Subcommands.Any(item => item.Name == command))
        return await DevInstance.Forward(args);

    return await root.Parse(args).InvokeAsync(new InvocationConfiguration
    {
        EnableDefaultExceptionHandler = false,
        ProcessTerminationTimeout = TimeSpan.FromSeconds(10),
    });
}
catch (OperationCanceledException)
{
    return 130;
}
catch (Exception error) when (error is ArgumentException or IOException or COMException or UnauthorizedAccessException or
    InvalidDataException or JsonException or Win32Exception or Microsoft.Data.Sqlite.SqliteException or OverflowException)
{
    Console.Error.WriteLine($"orisumi-dev: {error.Message}");
    return error is ArgumentException ? 2 : 1;
}
