using System.Text;

namespace Orisumi.Supervisor;

// Appends like the collectors' logs; written only when something changes.
internal sealed class SupervisorLog(string directory)
{
    internal void Info(string message) => Write("out", message);
    internal void Error(string message) => Write("err", message);

    private void Write(string stream, string message)
    {
        try
        {
            Directory.CreateDirectory(directory);
            using var output = new FileStream(Path.Combine(directory, $"supervisor.{stream}.log"), FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            output.Write(Encoding.UTF8.GetBytes($"{DateTimeOffset.Now:O} pid={Environment.ProcessId} {message}{Environment.NewLine}"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{message}{Environment.NewLine}{error.Message}");
        }
    }
}
