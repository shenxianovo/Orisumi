using System.Text;

namespace Orisumi.Core;

internal static class RedirectedOutput
{
    // Redirected output would otherwise use the console code page (936 on a Chinese Windows) and lose what it can't encode.
    // Setting Console.OutputEncoding instead would also change the code page of the console the process was started from.
    internal static void UseUtf8()
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        if (Console.IsOutputRedirected) Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
        if (Console.IsErrorRedirected) Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
    }
}
