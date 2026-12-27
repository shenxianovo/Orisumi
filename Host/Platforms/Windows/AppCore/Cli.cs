using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orisumi.App;

/// Where the CLI and the instance are. Installed, the tray sits in `<store>\app\host\` next to `orisumi.exe`;
/// from a checkout, `--cli` and `--store` say which host and instance to read.
internal sealed record AppConfiguration(string Cli, string? Store, bool Installed)
{
    internal const string Usage = "Usage: orisumi-app [--cli <path-to-orisumi.exe>] [--store <directory>]";

    internal static AppConfiguration Parse(string[] arguments, string executable)
    {
        string? cli = null, store = null;
        for (var index = 0; index < arguments.Length; index += 2)
        {
            if (index + 1 >= arguments.Length || arguments[index + 1].Length == 0) throw new ArgumentException(Usage);
            var value = Path.GetFullPath(arguments[index + 1]);
            switch (arguments[index])
            {
                case "--cli" when cli is null: cli = value; break;
                case "--store" when store is null: store = value; break;
                default: throw new ArgumentException(Usage);
            }
        }
        var installed = InstalledStore(executable);
        // The installed path, not this file's directory: an update moves the running program's directory away.
        cli ??= installed is null ? throw new ArgumentException("Pass --cli when running from a checkout.\n\n" + Usage)
            : Path.Combine(installed, "app", "host", "orisumi.exe");
        return new(cli, store ?? installed, arguments.Length == 0 && installed is not null);
    }

    internal static string? InstalledStore(string executable)
    {
        var host = Path.GetDirectoryName(Path.GetFullPath(executable));
        var app = Path.GetDirectoryName(host);
        return string.Equals(Path.GetFileName(host), "host", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetFileName(app), "app", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(app) : null;
    }

    internal string Executable => Path.Combine(Path.GetDirectoryName(Cli)!, "orisumi-app.exe");

    internal string Window => Path.Combine(Path.GetDirectoryName(Cli)!, "orisumi-window.exe");

    /// Names one instance for single-instance objects: one icon and one window per instance and user session.
    internal string Key => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((Store ?? Cli).ToUpperInvariant())))[..16];

    /// What the window is started with: the same host and instance as the tray.
    internal IEnumerable<string> Arguments => Store is null ? ["--cli", Cli] : ["--cli", Cli, "--store", Store];

    /// The instance name from `<store>\instance.json`; null when it can't be read yet.
    internal string? InstanceName()
    {
        if (Store is null) return null;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Store, "instance.json")));
            return json.RootElement.TryGetProperty("name", out var name) ? name.GetString() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}

internal sealed class CliException(string message) : Exception(message);

/// The limits are in seconds. Without one, a command that hangs would leave the last state on show for good.
internal sealed class Cli(AppConfiguration configuration, int reading = 15, int acting = 90)
{
    internal async Task<Today> Today()
    {
        var today = App.Today.Parse(await Run("today", reading));
        // The CLI split the day by the time zone of this moment. This process still has the one it started in.
        TimeZoneInfo.ClearCachedData();
        return today;
    }

    internal Task Capture(string action) => Run(action, acting);

    private async Task<string> Run(string capture, int limit)
    {
        var start = new ProcessStartInfo(configuration.Cli)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (configuration.Store is { } store) { start.ArgumentList.Add("--store"); start.ArgumentList.Add(store); }
        start.ArgumentList.Add("capture");
        start.ArgumentList.Add(capture);

        Process process;
        try { process = Process.Start(start) ?? throw new CliException($"Could not start {configuration.Cli}"); }
        catch (System.ComponentModel.Win32Exception error) { throw new CliException($"Can't run {Path.GetFileName(configuration.Cli)}: {error.Message}"); }
        using (process)
        using (var over = new CancellationTokenSource(TimeSpan.FromSeconds(limit)))
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(over.Token);
            if (process.ExitCode != 0)
            {
                // The CLI wraps its error at 80 columns when redirected; one line reads better in a menu or message box.
                var message = string.Join(' ', (await errors.WaitAsync(over.Token)).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                if (message.StartsWith("orisumi: ", StringComparison.Ordinal)) message = message["orisumi: ".Length..];
                throw new CliException(message.Length > 0 ? message : $"orisumi capture {capture} exited with code {process.ExitCode}");
            }
            return await output.WaitAsync(over.Token);
        }
        catch (OperationCanceledException)
        {
            // Not what it started: a supervisor may be among it.
            try { process.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { } // It has just ended.
            throw new CliException($"orisumi capture {capture} did not finish within {limit} seconds");
        }
        catch (IOException error) { throw new CliException($"orisumi capture {capture}: {error.Message}"); }
    }
}
