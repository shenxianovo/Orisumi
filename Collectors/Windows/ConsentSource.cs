using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Orisumi.Collectors.Windows;

internal sealed unsafe partial class ConsentSource(string capability, Action wake, Action<string, string, int> report, Action<string> broken,
    string store = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore") : IDisposable
{
    private const uint QueryValue = 1, EnumerateKeys = 8, Notify = 16;
    private string Channel => capability == "webcam" ? "camera_access" : "microphone_access";
    private SafeRegistryHandle? watched;
    private EventWaitHandle? signal;
    private RegisteredWaitHandle? wait;

    [StructLayout(LayoutKind.Sequential)]
    private struct ValueEntry { internal char* Name; internal uint Length; internal long* Data; internal uint Type; }
    [LibraryImport("advapi32")] private static partial int RegQueryMultipleValuesW(SafeRegistryHandle key, ValueEntry* values,
        uint count, void* buffer, ref uint bytes);

    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyExW(SafeRegistryHandle parent, string name, uint options, uint access, out SafeRegistryHandle key);
    [LibraryImport("advapi32")]
    private static partial int RegEnumKeyExW(SafeRegistryHandle key, uint index, char* name, ref uint length,
        nint reserved, nint className, nint classLength, nint lastWrite);
    [LibraryImport("advapi32")] private static partial int RegNotifyChangeKeyValue(SafeRegistryHandle key, int subtree,
        uint filter, SafeWaitHandle signal, int asynchronous);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegGetValueW(SafeRegistryHandle key, nint subkey, string name, uint flags,
        out uint type, out long value, ref uint size);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueExW(SafeRegistryHandle key, string name, nint reserved,
        out uint type, nint data, out uint size);

    private SafeRegistryHandle? Open(SafeRegistryHandle parent, string name, uint access, out bool known)
    {
        var error = RegOpenKeyExW(parent, name, 0, access, out var key);
        if (name == store && error is 2 or 3) broken("consent_store");
        known = error is 0 or 2 or 3 or 1018; // includes absent/deleted keys
        report(Channel, $"RegOpenKeyExW({name}, {access})", known ? 0 : error);
        if (error == 0) return key;
        key.Dispose();
        return null;
    }

    internal MediaRead<AccessSample> Read()
    {
        List<AccessSample> entries = [];
        using var user = Registry.CurrentUser.Handle;
        // The manual-reset event remains signalled even if the wait callback could not post its message.
        if (signal?.WaitOne(0) == true) Dispose();
        if (wait == null) Watch(user);
        using var root = Open(user, store + "\\" + capability, EnumerateKeys, out var complete);
        if (root != null) Children(root, packaged: true);
        return new(entries, complete);

        void Children(SafeRegistryHandle parent, bool packaged)
        {
            char* buffer = stackalloc char[256]; // registry key component limit, plus terminator
            for (uint i = 0; ; i++)
            {
                uint size = 256;
                var error = RegEnumKeyExW(parent, i, buffer, ref size, 0, 0, 0, 0);
                report(Channel, $"RegEnumKeyExW({capability}, packaged={packaged})", error == 259 ? 0 : error);
                if (error == 259) break;
                if (error != 0) { complete = false; break; }
                var name = new string(buffer, 0, (int)size);
                var branch = packaged && name.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase);
                using var key = Open(parent, name, branch ? EnumerateKeys : QueryValue, out var known);
                if (key == null)
                {
                    if (!known) complete = false;
                    if (!known && !branch) entries.Add(new(new(packaged, name), default));
                    continue;
                }
                if (branch) { Children(key, packaged: false); continue; }
                var sample = ReadEntry(key, new(packaged, name), out var readable);
                complete &= readable;
                if (sample != null) entries.Add(sample);
            }
        }
    }

    internal AccessSample? ByName(AccessKey entry, out bool complete)
    {
        using var user = Registry.CurrentUser.Handle;
        var path = store + "\\" + capability + (entry.Packaged ? "\\" : "\\NonPackaged\\") + entry.Name;
        using var key = Open(user, path, QueryValue, out complete);
        if (key == null) return complete ? null : new(entry, default);
        return ReadEntry(key, entry, out complete);
    }

    private AccessSample? ReadEntry(SafeRegistryHandle key, AccessKey entry, out bool complete)
    {
        const string startName = "LastUsedTimeStart", stopName = "LastUsedTimeStop";
        var op = $"RegQueryMultipleValuesW({entry.Name})";
        complete = true;
        fixed (char* start = startName, stop = stopName)
        {
            var values = stackalloc ValueEntry[2];
            values[0] = new() { Name = start };
            values[1] = new() { Name = stop };
            long* buffer = stackalloc long[2];
            uint size = 16;
            var error = RegQueryMultipleValuesW(key, values, 2, buffer, ref size);
            if (error == 1018) return null; // deleted key
            // A missing or oversized value prevents the pair read. Inspect metadata only;
            // never use separate queries to reconstruct the pair.
            if (error is 2 or 234 && (Malformed(startName) || Malformed(stopName))) broken("consent_entry.type");
            if (error == 2)
            {
                // The pair did not exist. A single start can still establish the entry;
                // never combine it with a stop from a different instant.
                size = 8;
                error = RegGetValueW(key, 0, startName, 0x40, out _, out var single, ref size);
                if (error is 2 or 1018 || (error == 0 && single <= 0)) return null;
                report(Channel, error == 0 ? op : $"RegGetValueW({entry.Name}\\{startName})", error == 0 ? 2 : error);
                complete = error == 0;
                return new(entry, new(complete ? single : null, null));
            }
            if (error != 0)
            {
                report(Channel, op, error);
                complete = false;
                return new(entry, default);
            }
            long? Value(ValueEntry value) => value.Type == 11 && value.Length == 8 ? *value.Data : null;
            var started = Value(values[0]);
            var stopped = Value(values[1]);
            if (!started.HasValue || !stopped.HasValue) broken("consent_entry.type");
            report(Channel, op, started.HasValue && stopped.HasValue ? 0 : 13);
            complete = started.HasValue;
            return started <= 0 ? null : new(entry, new(started, stopped));
        }

        bool Malformed(string name) =>
            RegQueryValueExW(key, name, 0, out var type, 0, out var length) == 0 && (type != 11 || length != 8);
    }

    private void Watch(SafeRegistryHandle user)
    {
        // When a capability key is absent, watch its parent for the key's creation.
        watched = Open(user, store + "\\" + capability, Notify, out _) ?? Open(user, store, Notify, out _);
        if (watched == null) return;
        signal = new(false, EventResetMode.ManualReset);
        var error = RegNotifyChangeKeyValue(watched, 1, 1 | 4, signal.SafeWaitHandle, 1); // name and last set
        report(Channel, "RegNotifyChangeKeyValue", error);
        if (error != 0) { Dispose(); return; }
        wait = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => wake(), null, -1, true);
    }

    // A registry change notification is one-shot. Arm the next watch before reading the subtree.
    public void Dispose()
    {
        wait?.Unregister(null);
        wait = null;
        watched?.Dispose();
        watched = null;
        signal?.Dispose();
        signal = null;
    }
}
