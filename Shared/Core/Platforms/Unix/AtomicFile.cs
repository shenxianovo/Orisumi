using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Orisumi.Core;

public static partial class AtomicFile
{
    public static partial void Replace(string source, string destination)
    {
        if (Rename(source, destination) != 0)
            throw new IOException($"Could not replace {destination}", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
    private static extern int Rename(string source, string destination);
}
