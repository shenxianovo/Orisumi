using System.Runtime.InteropServices;
using System.CommandLine;
using System.ComponentModel;
using System.Text.Json;
using Orisumi.Cli;
using Orisumi.Core;
using Orisumi.Desktop;
using Microsoft.Data.Sqlite;
using Spectre.Console;

RedirectedOutput.UseUtf8();
if (Console.IsInputRedirected)
    Console.SetIn(new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.UTF8));

try
{
    var parsed = Commands.Parse(Commands.Create(), args);
    return await parsed.InvokeAsync(new InvocationConfiguration
    {
        EnableDefaultExceptionHandler = false,
        // CaptureLifetime owns shutdown for resident collectors. Two SIGTERM handlers can race during disposal.
        ProcessTerminationTimeout = parsed.CommandResult.Command.Name == "capture" ? null : TimeSpan.FromSeconds(10),
    });
}
catch (OperationCanceledException)
{
    return 130;
}
catch (Exception error) when (error is ArgumentException or IOException or COMException or UnauthorizedAccessException or
    InvalidDataException or JsonException or Win32Exception or SqliteException)
{
    var console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(Console.Error) });
    console.Write(new Text($"orisumi: {error.Message}{Environment.NewLine}", new Style(Color.Red)));
    return error switch { ArgumentException => 2, NeedsAdministratorException => NeedsAdministratorException.ExitCode, _ => 1 };
}
