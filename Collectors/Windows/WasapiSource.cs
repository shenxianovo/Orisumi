using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Orisumi.Collectors.Windows;

// Raw vtable calls on win-x64. Each endpoint owns its manager and each observed session owns its control.
internal delegate int CreateAudioEnumerator(out nint enumerator);
internal sealed unsafe partial class WasapiSource(Func<uint, nuint, nint, bool> post, Action<string, string, int> report,
    CreateAudioEnumerator createEnumerator) : IDisposable
{
    internal WasapiSource(nint window, Action<string, string, int> report) : this(
        (message, token, data) => Native.PostMessage(window, message, token, data) != 0, report,
        (out nint result) => CoCreateInstance(EnumeratorClass, 0, 1, EnumeratorInterface, out result)) { }
    private static readonly Guid EnumeratorClass = new("bcde0395-e52f-467c-8e3d-c4579291692e");
    private static readonly Guid EnumeratorInterface = new("a95664d2-9614-4f35-a746-de8db63617e6");
    private static readonly Guid ManagerInterface = new("77aa99a0-1bd6-484f-8bc7-2c654c9a9b6f");
    private static readonly Guid ControlInterface = new("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d");
    private static readonly Guid UnknownInterface = new("00000000-0000-0000-c000-000000000046");
    private const int DeviceInvalidated = unchecked((int)0x88890004);

    [LibraryImport("ole32")] private static partial int CoInitializeEx(nint reserved, uint flags);
    [LibraryImport("ole32")] private static partial void CoUninitialize();
    [LibraryImport("ole32")] private static partial int CoCreateInstance(in Guid cls, nint outer, uint context, in Guid iid, out nint result);
    [LibraryImport("ole32")] private static partial int PropVariantClear(ref PropVariant value);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(8)] internal nint Text;
    }
    private static nint Slot(nint obj, int slot) => (*(nint**)obj)[slot];
    private static int GetPointer(nint obj, int slot, out nint result)
    {
        nint pointer = 0;
        var hr = ((delegate* unmanaged<nint, nint*, int>)Slot(obj, slot))(obj, &pointer);
        result = pointer;
        return hr;
    }
    private static int Item(nint obj, int slot, int index, out nint result)
    {
        nint pointer = 0;
        var hr = ((delegate* unmanaged<nint, int, nint*, int>)Slot(obj, slot))(obj, index, &pointer);
        result = pointer;
        return hr;
    }
    private static int Number(nint obj, int slot, out int result)
    {
        int number = 0;
        var hr = ((delegate* unmanaged<nint, int*, int>)Slot(obj, slot))(obj, &number);
        result = number;
        return hr;
    }
    private static int Subscribe(nint obj, int slot, nint sink) =>
        ((delegate* unmanaged<nint, nint, int>)Slot(obj, slot))(obj, sink);

    // IUnknown is COM's canonical object identity. The caller owns a live interface reference.
    private static nint Identity(nint p)
    {
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(p, in UnknownInterface, out var identity));
        Marshal.Release(identity);
        return identity;
    }

    private sealed class Control(nint pointer, nint identity, nint token, string? instance)
    {
        internal readonly nint Pointer = pointer;
        internal readonly nint Identity = identity, Token = token;
        internal long FirstObserved = DateTime.UtcNow.ToFileTimeUtc();
        internal readonly string Handle = Guid.NewGuid().ToString("N");
        internal string? Instance = instance;
        internal nint Sink;
        internal bool Listed;
        internal AudioSample? Last;
        internal void Dispose()
        {
            if (Sink != 0) { Subscribe(Pointer, 11, Sink); Marshal.Release(Sink); }
            Marshal.Release(Pointer);
        }
    }

    private sealed class Endpoint(string id, string channel, nuint token, nint manager, SessionInbox inbox)
    {
        internal readonly string Id = id, Channel = channel;
        internal readonly nuint Token = token;
        internal readonly nint Manager = manager;
        internal readonly SessionInbox Inbox = inbox;
        internal readonly List<Control> Controls = [];
        internal nint NextControl;
        internal nint Sink;
        internal string? Name;
        internal void Dispose()
        {
            Inbox.Close();
            if (Sink != 0) { Subscribe(Manager, 7, Sink); Marshal.Release(Sink); }
            foreach (var control in Controls) control.Dispose();
            Marshal.Release(Manager);
        }
    }

    private readonly Dictionary<string, Endpoint> endpoints = [];
    private bool initialized;
    private nint enumerator, endpointSink;
    // The source is retained across interruptions, so endpoint tokens are never reused by this window.
    private nuint nextToken;

    private bool Ok(string channel, string api, int hr)
    {
        report(channel, api, hr < 0 ? hr : 0);
        return hr >= 0;
    }

    private string? Text(string channel, nint obj, int slot, string api)
    {
        if (!Ok(channel, api, GetPointer(obj, slot, out var text))) return null;
        try { return Marshal.PtrToStringUni(text); }
        finally { Marshal.FreeCoTaskMem(text); }
    }

    private bool Open(string channel)
    {
        if (!initialized) initialized = Ok(channel, "CoInitializeEx", CoInitializeEx(0, 0)); // COINIT_MULTITHREADED
        if (!initialized) return false;
        if (enumerator == 0 && !Ok(channel, "CoCreateInstance(MMDeviceEnumerator)",
            createEnumerator(out enumerator))) return false;
        if (endpointSink == 0)
        {
            var sink = (nint)ComInterfaceMarshaller<IMMNotificationClient>.ConvertToUnmanaged(new EndpointEvents(() =>
                post(MediaSource.AudioChanged, 0, 0)));
            if (Ok(channel, "RegisterEndpointNotificationCallback", Subscribe(enumerator, 6, sink))) endpointSink = sink;
            else Marshal.Release(sink);
        }
        return true;
    }

    internal MediaRead<AudioSample> Read(string channel)
    {
        List<AudioSample> samples = [];
        if (!Open(channel)) return new(samples, false);
        nint collection = 0;
        var flow = channel == "microphone" ? 1 : 0;
        var hr = ((delegate* unmanaged<nint, int, uint, nint*, int>)Slot(enumerator, 3))(enumerator, flow, 1, &collection);
        if (!Ok(channel, "EnumAudioEndpoints", hr)) return new(samples, false);
        var discovered = new HashSet<string>();
        var endpointsComplete = true;
        var complete = true;
        try
        {
            if (!Ok(channel, "IMMDeviceCollection.GetCount", Number(collection, 3, out var count))) return new(samples, false);
            for (var i = 0; i < count; i++)
            {
                if (!Ok(channel, "IMMDeviceCollection.Item", Item(collection, 4, i, out var device))) { endpointsComplete = false; continue; }
                try
                {
                    var id = Text(channel, device, 5, "IMMDevice.GetId");
                    if (id == null) { endpointsComplete = false; continue; }
                    discovered.Add(id);
                    if (!endpoints.TryGetValue(id, out var endpoint))
                    {
                        var iid = ManagerInterface;
                        nint manager = 0;
                        hr = ((delegate* unmanaged<nint, Guid*, uint, nint, nint*, int>)Slot(device, 3))(device, &iid, 23, 0, &manager);
                        if (!Ok(channel, "IMMDevice.Activate(IAudioSessionManager2)", hr)) { complete = false; continue; }
                        var token = ++nextToken;
                        var inbox = new SessionInbox(ticket => post(MediaSource.AudioCreated, token, ticket),
                            p => Marshal.AddRef(p), p => Marshal.Release(p));
                        endpoints[id] = endpoint = new(id, channel, token, manager, inbox);
                    }
                    endpoint.Name = FriendlyName(channel, device);
                    complete &= ReadEndpoint(endpoint, samples);
                }
                finally { Marshal.Release(device); }
            }
        }
        finally { Marshal.Release(collection); }
        if (endpointsComplete)
            foreach (var e in endpoints.Values.Where(e => e.Channel == channel && !discovered.Contains(e.Id)).ToArray())
            {
                foreach (var c in e.Controls)
                    if (c.Last != null) samples.Add(c.Last with { Ended = true, Running = false });
                endpoints.Remove(e.Id);
                e.Dispose();
            }
        return new(samples, endpointsComplete && complete);
    }

    private string? FriendlyName(string channel, nint device)
    {
        if (!Ok(channel, "IMMDevice.OpenPropertyStore", Item(device, 4, 0, out var properties))) return null;
        try
        {
            var key = PropertyKey.FriendlyName;
            var value = new PropVariant();
            var hr = ((delegate* unmanaged<nint, PropertyKey*, PropVariant*, int>)Slot(properties, 5))(properties, &key, &value);
            try
            {
                if (!Ok(channel, "IPropertyStore.GetValue(PKEY_Device_FriendlyName)", hr)) return null;
                if (!Ok(channel, "PKEY_Device_FriendlyName (VT_LPWSTR)", value.Type == 31 && value.Text != 0 ? 0 : unchecked((int)0x8007000d)))
                    return null;
                return Marshal.PtrToStringUni(value.Text);
            }
            finally { PropVariantClear(ref value); }
        }
        finally { Marshal.Release(properties); }
    }

    // Consume the callback-owned reference on the loop. A notification-only session is sampled
    // even when the enumerator has never included it. Once listed, normal disappearance applies.
    internal void Created(nuint token, nint ticket, Action<string, AudioSample> observe)
    {
        var e = endpoints.Values.FirstOrDefault(e => e.Token == token);
        if (e == null) return;
        var (p, firstObserved) = e.Inbox.Take(ticket);
        if (p == 0) return;
        try
        {
            List<AudioSample> ended = [];
            Discover(e, p, ended, out var control);
            foreach (var previous in ended) observe(e.Channel, previous);
            if (control == null) return;
            control.FirstObserved = Math.Min(firstObserved, control.FirstObserved);
            var sample = Sample(e, control, created: true)!;
            if (sample.Ended) Retire(e, control);
            observe(e.Channel, sample);
        }
        finally { Marshal.Release(p); }
    }

    private bool ReadEndpoint(Endpoint e, List<AudioSample> samples)
    {
        if (e.Sink == 0)
        {
            var sink = (nint)ComInterfaceMarshaller<IAudioSessionNotification>.ConvertToUnmanaged(new AudioCreation(e.Inbox));
            if (Ok(e.Channel, "IAudioSessionManager2.RegisterSessionNotification", Subscribe(e.Manager, 6, sink))) e.Sink = sink;
            else Marshal.Release(sink);
        }
        var seen = new HashSet<Control>();
        var hr = GetPointer(e.Manager, 5, out var list);
        var complete = Ok(e.Channel, "GetSessionEnumerator", hr);
        if (hr is DeviceInvalidated or unchecked((int)0x88890010) or unchecked((int)0x800706ba))
        {
            // A replacement audio service can expose the same endpoint ID with a different manager.
            endpoints.Remove(e.Id);
            e.Dispose();
            return false;
        }
        if (complete)
        {
            try
            {
                complete = Ok(e.Channel, "IAudioSessionEnumerator.GetCount", Number(list, 3, out var count));
                for (var i = 0; i < count; i++)
                {
                    if (!Ok(e.Channel, "IAudioSessionEnumerator.GetSession", Item(list, 4, i, out var p))) { complete = false; continue; }
                    try
                    {
                        complete &= Discover(e, p, samples, out var control);
                        if (control != null) { control.Listed = true; seen.Add(control); }
                    }
                    finally { Marshal.Release(p); }
                }
            }
            finally { Marshal.Release(list); }
        }
        foreach (var control in e.Controls.ToArray())
        {
            if (!complete || !control.Listed || seen.Contains(control))
            {
                var sample = Sample(e, control, created: false);
                if (sample is { Ended: false })
                {
                    // Separate COM wrappers can describe the same live engine session.
                    // Consume a queued creation while both controls still identify that lifetime.
                    control.FirstObserved = e.Inbox.DiscardObserved(p => SameLiveSession(p, control), control.FirstObserved);
                    samples.Add(control.Last = sample with { FirstObservedFiletime = control.FirstObserved });
                    continue;
                }
                if (sample != null) samples.Add(sample);
            }
            else if (control.Last != null) samples.Add(control.Last with { Ended = true, Running = false });
            Retire(e, control);
        }
        return complete;
    }

    private bool Discover(Endpoint e, nint p, List<AudioSample> samples, out Control? control)
    {
        control = null;
        var identity = Identity(p);
        control = e.Controls.Find(c => c.Identity == identity);
        if (control != null) return true;
        var query = Marshal.QueryInterface(p, in ControlInterface, out var p2);
        if (query == DeviceInvalidated) return true;
        if (!Ok(e.Channel, $"QueryInterface(IAudioSessionControl2) object={identity:X}", query)) return false;
        try
        {
            var system = ((delegate* unmanaged<nint, int>)Slot(p2, 15))(p2);
            if (system == DeviceInvalidated) return true;
            if (!Ok(e.Channel, $"IsSystemSoundsSession object={identity:X}", system)) return false;
            if (system == 0) return true;
            var hr = ReadSessionText(e.Channel, p2, 13, $"GetSessionInstanceIdentifier object={identity:X}", out var instance);
            if (hr == DeviceInvalidated) return true;
            foreach (var known in e.Controls.Where(c => c.Instance == null))
                ReadSessionText(e.Channel, known.Pointer, 13, $"GetSessionInstanceIdentifier object={known.Identity:X}", out known.Instance);
            control = e.Controls.Find(c => instance != null && c.Instance == instance);
            // Shared (cross-process) sessions can reuse the exact instance identifier after expiration.
            // The old control still reports Expired while the new control reports Inactive or Active.
            if (control is { Last: { } previous } && control.Pointer != p2)
            {
                hr = Number(control.Pointer, 3, out var oldState);
                if (hr == DeviceInvalidated || (Ok(e.Channel, $"IAudioSessionControl.GetState {control.Handle}", hr) && oldState == 2))
                {
                    samples.Add(previous with { Running = false, Ended = true });
                    Retire(e, control);
                    control = null;
                }
            }
            if (control == null)
            {
                Marshal.AddRef(p2);
                e.Controls.Add(control = new(p2, identity, ++e.NextControl, instance));
            }
            control.Instance ??= instance;
            return true;
        }
        finally { Marshal.Release(p2); }
    }

    private static void Retire(Endpoint e, Control c)
    {
        if (c.Last != null) e.Inbox.DiscardObserved(p => Identity(p) == c.Identity, c.FirstObserved);
        e.Controls.Remove(c);
        c.Dispose();
    }

    private static bool SameLiveSession(nint pending, Control sampled)
    {
        if (Identity(pending) == sampled.Identity) return true;
        if (sampled.Instance == null || Marshal.QueryInterface(pending, in ControlInterface, out var p2) < 0) return false;
        try
        {
            if (GetPointer(p2, 13, out var text) < 0) return false;
            try
            {
                return Marshal.PtrToStringUni(text) == sampled.Instance &&
                    Number(p2, 3, out var queuedState) >= 0 && queuedState != 2 &&
                    Number(sampled.Pointer, 3, out var currentState) >= 0 && currentState != 2;
            }
            finally { Marshal.FreeCoTaskMem(text); }
        }
        finally { Marshal.Release(p2); }
    }

    internal void Disconnected(nuint endpoint, nint session, Action<string, AudioSample> end)
    {
        var e = endpoints.Values.FirstOrDefault(e => e.Token == endpoint);
        if (e?.Controls.Find(c => c.Token == session) is not { } c) return;
        if (c.Last != null) end(e.Channel, c.Last with { Running = false, Ended = true });
        Retire(e, c);
    }

    private int ReadSessionText(string channel, nint pointer, int slot, string api, out string? value)
    {
        var hr = GetPointer(pointer, slot, out var text);
        value = null;
        if (hr != DeviceInvalidated && Ok(channel, api, hr))
        {
            try { value = Marshal.PtrToStringUni(text); }
            finally { Marshal.FreeCoTaskMem(text); }
        }
        return hr;
    }

    private AudioSample? Sample(Endpoint e, Control c, bool created)
    {
        if (c.Sink == 0)
        {
            var direction = (nuint)(e.Channel == "microphone" ? 1 : 2);
            var sink = (nint)ComInterfaceMarshaller<IAudioSessionEvents>.ConvertToUnmanaged(new AudioEvents(
                () => post(MediaSource.AudioChanged, direction, 0), () => post(MediaSource.AudioDisconnected, e.Token, c.Token)));
            var registration = Subscribe(c.Pointer, 10, sink);
            if (registration == DeviceInvalidated) { Marshal.Release(sink); return Ended(); }
            if (Ok(e.Channel, $"IAudioSessionControl.RegisterAudioSessionNotification {c.Handle}", registration)) c.Sink = sink;
            else Marshal.Release(sink);
        }
        var hr = Number(c.Pointer, 3, out var state);
        if (hr == DeviceInvalidated) return Ended();
        var ok = Ok(e.Channel, $"IAudioSessionControl.GetState {c.Handle}", hr);
        var expired = ok && state == 2;
        if (expired && (!created || c.Last != null)) return Ended();
        var pidHr = Number(c.Pointer, 14, out var pid);
        if (pidHr == DeviceInvalidated) return Ended();
        var hasPid = Ok(e.Channel, $"IAudioSessionControl2.GetProcessId {c.Handle}", pidHr);
        if (ReadSessionText(e.Channel, c.Pointer, 12, $"GetSessionIdentifier {c.Handle}", out var identifier) == DeviceInvalidated) return Ended();
        if (c.Instance == null && ReadSessionText(e.Channel, c.Pointer, 13, $"GetSessionInstanceIdentifier object={c.Identity:X}", out c.Instance) == DeviceInvalidated)
            return Ended();
        return c.Last = new(e.Id, e.Name, c.Handle, identifier, c.Instance, hasPid ? unchecked((uint)pid) : null, false, ok ? state == 1 : null,
            expired, c.FirstObserved);

        AudioSample? Ended() => c.Last != null ? c.Last with { Ended = true, Running = false }
            : created ? new(e.Id, e.Name, c.Handle, null, c.Instance, null, false, false, true, c.FirstObserved) : null;
    }

    public void Dispose()
    {
        foreach (var e in endpoints.Values) e.Dispose();
        endpoints.Clear();
        if (endpointSink != 0) { Subscribe(enumerator, 7, endpointSink); Marshal.Release(endpointSink); endpointSink = 0; }
        if (enumerator != 0) { Marshal.Release(enumerator); enumerator = 0; }
        if (initialized) { CoUninitialize(); initialized = false; }
    }
}
