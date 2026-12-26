using System.Runtime.InteropServices;
using System.CommandLine;
using System.ComponentModel;
using System.Text.Json;
using Orisumi.Cli;
using Orisumi.Core;
using Microsoft.Data.Sqlite;
using Spectre.Console;

RedirectedOutput.UseUtf8();
if (Console.IsInputRedirected)
    Console.SetIn(new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.UTF8));

try
{
    var root = Commands.Create();
    if (await Commands.Forward(root, args) is int collectorExitCode)
        return collectorExitCode;

    return await Commands.Parse(root, args).InvokeAsync(new InvocationConfiguration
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
    InvalidDataException or JsonException or Win32Exception or SqliteException)
{
    var console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(Console.Error) });
    console.Write(new Text($"orisumi: {error.Message}{Environment.NewLine}", new Style(Color.Red)));
    return error is ArgumentException ? 2 : 1;
}
