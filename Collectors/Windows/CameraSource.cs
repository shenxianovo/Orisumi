using System.Runtime.InteropServices;

namespace Orisumi.Collectors.Windows;

internal sealed unsafe partial class CameraSource(nint window, Action<string, string, int> report) : IDisposable
{
    private static readonly Guid VideoCamera = new("e5323777-f976-4f5b-9b55-b94699c46e44");
    private nint registration;

    // CM_NOTIFY_FILTER's union includes WCHAR InstanceId[MAX_DEVICE_ID_LEN] (200 WCHARs).
    [StructLayout(LayoutKind.Sequential, Size = 416)]
    private struct Filter { internal uint Size, Flags, Type, Reserved; internal Guid Class; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo { internal uint Size; internal Guid Class; internal uint DevInst; internal nint Reserved; }

    [LibraryImport("cfgmgr32")] private static partial int CM_Register_Notification(in Filter filter, nint context,
        delegate* unmanaged<nint, nint, uint, nint, uint, uint> callback, out nint registration);
    [LibraryImport("cfgmgr32")] private static partial int CM_Unregister_Notification(nint registration);
    [LibraryImport("setupapi", SetLastError = true)] private static partial nint SetupDiGetClassDevsW(in Guid category, nint enumerator, nint parent, uint flags);
    [LibraryImport("setupapi", SetLastError = true)] private static partial int SetupDiEnumDeviceInterfaces(nint set, nint device, in Guid category, uint index, ref DeviceInfo item);
    [LibraryImport("setupapi", SetLastError = true)] private static partial int SetupDiGetDeviceInterfaceDetailW(nint set, in DeviceInfo item, byte* detail, uint size, out uint needed, ref DeviceInfo device);
    [LibraryImport("setupapi", SetLastError = true)] private static partial int SetupDiGetDeviceInstanceIdW(nint set, in DeviceInfo device, char* text, uint size, out uint needed);
    [LibraryImport("setupapi", SetLastError = true)] private static partial int SetupDiGetDeviceRegistryPropertyW(nint set, in DeviceInfo device, uint property, out uint type, byte* buffer, uint size, out uint needed);
    [LibraryImport("setupapi")] private static partial int SetupDiDestroyDeviceInfoList(nint set);

    [UnmanagedCallersOnly]
    private static uint Changed(nint registration, nint window, uint action, nint data, uint size)
    {
        Native.PostMessage(window, MediaSource.CameraChanged, 0, 0);
        return 0;
    }

    internal MediaRead<CameraSample> Read()
    {
        if (registration == 0)
        {
            var filter = new Filter { Size = (uint)sizeof(Filter), Class = VideoCamera };
            report("camera", "CM_Register_Notification", CM_Register_Notification(filter, window, &Changed, out registration));
        }
        List<CameraSample> devices = [];
        var set = SetupDiGetClassDevsW(VideoCamera, 0, 0, 0x12); // PRESENT | DEVICEINTERFACE
        if (!Status("SetupDiGetClassDevsW", set != -1)) return new(devices, false);
        var complete = true;
        try
        {
            for (uint i = 0; ; i++)
            {
                var item = new DeviceInfo { Size = (uint)sizeof(DeviceInfo) };
                if (SetupDiEnumDeviceInterfaces(set, 0, VideoCamera, i, ref item) == 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    report("camera", "SetupDiEnumDeviceInterfaces", error == 259 ? 0 : error);
                    complete &= error == 259;
                    break;
                }
                var device = new DeviceInfo { Size = (uint)sizeof(DeviceInfo) };
                SetupDiGetDeviceInterfaceDetailW(set, item, null, 0, out var size, ref device);
                if (!Status("SetupDiGetDeviceInterfaceDetailW(size)", Marshal.GetLastPInvokeError() == 122)) { complete = false; continue; }
                var buffer = new byte[size];
                fixed (byte* detail = buffer)
                {
                    *(uint*)detail = 8; // sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W) on x64, path starts at byte 4
                    if (!Status("SetupDiGetDeviceInterfaceDetailW", SetupDiGetDeviceInterfaceDetailW(set, item, detail, size, out _, ref device) != 0))
                    { complete = false; continue; }
                    var path = new string((char*)(detail + 4));
                    devices.Add(new(path, Instance(set, device), Name(set, device)));
                }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return new(devices, complete);
    }

    private string? Instance(nint set, in DeviceInfo device)
    {
        char* text = stackalloc char[200]; // MAX_DEVICE_ID_LEN includes the terminator
        return Status("SetupDiGetDeviceInstanceIdW", SetupDiGetDeviceInstanceIdW(set, device, text, 200, out _) != 0) ? new string(text) : null;
    }

    private string? Name(nint set, in DeviceInfo device)
    {
        foreach (var property in new uint[] { 12, 0 }) // SPDRP_FRIENDLYNAME, SPDRP_DEVICEDESC
        {
            SetupDiGetDeviceRegistryPropertyW(set, device, property, out _, null, 0, out var size);
            var error = Marshal.GetLastPInvokeError();
            if (property == 12 && error == 13) continue; // optional friendly name is absent
            if (!Status("SetupDiGetDeviceRegistryPropertyW(size)", error == 122)) return null;
            fixed (byte* text = new byte[size])
                if (Status("SetupDiGetDeviceRegistryPropertyW", SetupDiGetDeviceRegistryPropertyW(set, device, property, out _, text, size, out _) != 0))
                    return Marshal.PtrToStringUni((nint)text);
        }
        return null;
    }

    private bool Status(string api, bool ok)
    {
        report("camera", api, ok ? 0 : Marshal.GetLastPInvokeError());
        return ok;
    }

    public void Dispose()
    {
        if (registration != 0) CM_Unregister_Notification(registration);
        registration = 0;
    }
}
