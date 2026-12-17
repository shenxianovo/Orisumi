namespace Orisumi.Collectors.Windows;

internal sealed class MediaSource(DesktopSource desktop, MediaOptions options) : IMediaSource
{
    internal const uint AudioChanged = 0x8002, AudioCreated = 0x8003, CameraChanged = 0x8004, AccessChanged = 0x8005, AudioDisconnected = 0x8006;
    private nint window;
    private WasapiSource? audio;
    private CameraSource? cameras;
    private readonly Dictionary<string, ConsentSource> consent = [];

    internal void Attach(nint hwnd) => window = hwnd;
    public void Start(Action<string> broken)
    {
        if (options.Microphone || options.AudioOutput) audio ??= new(window, desktop.ReadStatus);
        if (options.Camera) cameras = new(window, desktop.ReadStatus);
        if (options.Camera) consent["webcam"] = new("webcam", () => Native.PostMessage(window, AccessChanged, 1, 0), desktop.ReadStatus, broken);
        if (options.Microphone) consent["microphone"] = new("microphone", () => Native.PostMessage(window, AccessChanged, 2, 0), desktop.ReadStatus, broken);
    }

    public void Stop()
    {
        audio?.Dispose();
        cameras?.Dispose();
        cameras = null;
        foreach (var watcher in consent.Values) watcher.Dispose();
        consent.Clear();
    }

    public MediaRead<AudioSample> Audio(string channel) => audio!.Read(channel);
    public IReadOnlyList<ProcessFacts> ProcessChain(string channel, uint pid, ProcessFacts? known) => desktop.ProcessChain(channel, pid, known);
    public MediaRead<CameraSample> Cameras() => cameras!.Read();
    public MediaRead<AccessSample> Access(string capability) => consent[capability].Read();
    public AccessSample? AccessByName(string capability, AccessKey key, out bool complete) => consent[capability].ByName(key, out complete);

    internal void Dispatch(uint message, nuint kind, nint data, WindowsObservations observe)
    {
        if (!observe.Observing) return;
        switch (message)
        {
            case AudioCreated:
                audio?.Created(kind, data, (channel, sample) => observe.ObserveAudio(channel, sample));
                break;
            case AudioDisconnected:
                audio?.Disconnected(kind, data, observe.EndAudio);
                break;
            case AudioChanged:
                if (kind != 2) observe.RefreshMedia("microphone");
                if (kind != 1) observe.RefreshMedia("audio_output");
                break;
            case CameraChanged: observe.RefreshMedia("camera"); break;
            case AccessChanged:
                var capability = kind == 1 ? "webcam" : "microphone";
                if (consent.ContainsKey(capability))
                    observe.RefreshMedia(kind == 1 ? "camera_access" : "microphone_access");
                break;
        }
    }
}
