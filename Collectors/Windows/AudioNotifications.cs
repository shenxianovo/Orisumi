using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Orisumi.Collectors.Windows;

// Callbacks and the window thread share only ownership of undelivered COM references.
// Tickets also make messages from an old endpoint registration harmless after resume.
internal sealed class SessionInbox(Func<nint, bool> post, Action<nint> retain, Action<nint> release)
{
    internal readonly record struct Posted(nint Pointer, long FirstObserved);
    private readonly Dictionary<nint, Posted> queued = [];
    private nint next;
    private bool closed;

    internal void Post(nint session)
    {
        lock (queued)
        {
            if (closed) return;
            var ticket = ++next;
            retain(session);
            queued.Add(ticket, new(session, DateTime.UtcNow.ToFileTimeUtc()));
            if (post(ticket)) return;
            queued.Remove(ticket);
            release(session);
        }
    }

    internal Posted Take(nint ticket)
    {
        lock (queued) return queued.Remove(ticket, out var session) ? session : default;
    }

    internal void Close()
    {
        Posted[] pending;
        lock (queued)
        {
            closed = true;
            pending = queued.Values.ToArray();
            queued.Clear();
        }
        foreach (var session in pending) release(session.Pointer);
    }

    // Only the loop takes or closes posted references. Call COM outside the callback lock.
    internal long DiscardObserved(Func<nint, bool> sameLifetime, long firstObserved)
    {
        KeyValuePair<nint, Posted>[] pending;
        lock (queued)
        {
            if (queued.Count == 0) return firstObserved;
            pending = queued.ToArray();
        }
        foreach (var (ticket, session) in pending)
        {
            if (!sameLifetime(session.Pointer)) continue;
            var owned = Take(ticket);
            if (owned.Pointer == 0) continue;
            firstObserved = Math.Min(firstObserved, owned.FirstObserved);
            release(owned.Pointer);
        }
        return firstObserved;
    }
}

[GeneratedComInterface, Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08")]
internal partial interface IAudioSessionNotification
{
    [PreserveSig] int OnSessionCreated(nint session);
}

[GeneratedComClass]
internal sealed partial class AudioCreation(SessionInbox inbox) : IAudioSessionNotification
{
    public int OnSessionCreated(nint session) { inbox.Post(session); return 0; }
}

[GeneratedComInterface, Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8")]
internal partial interface IAudioSessionEvents
{
    [PreserveSig] int OnDisplayNameChanged(nint name, nint context);
    [PreserveSig] int OnIconPathChanged(nint path, nint context);
    [PreserveSig] int OnSimpleVolumeChanged(float volume, int mute, nint context);
    [PreserveSig] int OnChannelVolumeChanged(uint count, nint volumes, uint channel, nint context);
    [PreserveSig] int OnGroupingParamChanged(nint grouping, nint context);
    [PreserveSig] int OnStateChanged(int state);
    [PreserveSig] int OnSessionDisconnected(int reason);
}

[GeneratedComClass]
internal sealed partial class AudioEvents(Action wake, Action disconnect) : IAudioSessionEvents
{
    public int OnDisplayNameChanged(nint name, nint context) => 0;
    public int OnIconPathChanged(nint path, nint context) => 0;
    public int OnSimpleVolumeChanged(float volume, int mute, nint context) => 0;
    public int OnChannelVolumeChanged(uint count, nint volumes, uint channel, nint context) => 0;
    public int OnGroupingParamChanged(nint grouping, nint context) => 0;
    public int OnStateChanged(int state) { wake(); return 0; }
    public int OnSessionDisconnected(int reason) { disconnect(); return 0; }
}

[GeneratedComInterface, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
internal partial interface IMMNotificationClient
{
    [PreserveSig] int OnDeviceStateChanged(nint id, uint state);
    [PreserveSig] int OnDeviceAdded(nint id);
    [PreserveSig] int OnDeviceRemoved(nint id);
    [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, nint id);
    [PreserveSig] int OnPropertyValueChanged(nint id, PropertyKey key);
}

[GeneratedComClass]
internal sealed partial class EndpointEvents(Action wake) : IMMNotificationClient
{
    public int OnDeviceStateChanged(nint id, uint state) { wake(); return 0; }
    public int OnDeviceAdded(nint id) { wake(); return 0; }
    public int OnDeviceRemoved(nint id) { wake(); return 0; }
    public int OnDefaultDeviceChanged(int flow, int role, nint id) { wake(); return 0; }
    public int OnPropertyValueChanged(nint id, PropertyKey key) { wake(); return 0; }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PropertyKey(Guid Format, uint Id)
{
    internal static readonly PropertyKey FriendlyName = new(new("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
}
