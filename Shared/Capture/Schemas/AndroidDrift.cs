namespace Orisumi.Capture.Schemas;

public static partial class DriftSchemas
{
    private static readonly string[] AndroidEvents =
        ["SCREEN_ON", "SCREEN_OFF", "UNLOCKED", "LOCKED", "RESUMED", "PAUSED", "STOPPED", "STARTUP", "SHUTDOWN", "MEDIA_START", "MEDIA_STOP"];

    // Undeclared pending review: 8 shortcut, 9 share target.
    private static readonly DriftPolicy Android = new DriftPolicy.Declared(
        [
            .. AndroidEvents.Select(type => new Variant("type", type, "A screen, keyguard, activity, media playback or power change.", [])),
            Variant.Ignore("type", "code_3", "End of the system's daily statistics bucket."),
            Variant.Ignore("type", "code_4", "Start of the system's daily statistics bucket."),
            Variant.Ignore("type", "code_5", "Device configuration, such as rotation."),
            Variant.Ignore("type", "code_6", "The system used the package, not the person."),
            Variant.Ignore("type", "code_7", "Generic user interactions without media playback extras; android.media start and stop are captured."),
            Variant.Ignore("type", "code_10", "Notification metadata is covered by the notification listener."),
            Variant.Ignore("type", "code_11", "Background quota the system assigned to the app."),
            Variant.Ignore("type", "code_12", "Notification metadata is covered by the notification listener."),
            Variant.Ignore("type", "code_13", "Slice pinned by a privileged app."),
            Variant.Ignore("type", "code_14", "Slice pinned by an app."),
            Variant.Ignore("type", "code_19", "Service starts are mostly background scans, push and system keepalives."),
            Variant.Ignore("type", "code_20", "Service stops are mostly background scans, push and system keepalives."),
            Variant.Ignore("type", "code_21", "Foreground service carried over a statistics bucket."),
            Variant.Ignore("type", "code_22", "Foreground service carried over a statistics bucket."),
            Variant.Ignore("type", "code_24", "Activity destroyed after it had already stopped."),
            Variant.Ignore("type", "code_25", "The system saved its statistics."),
            Variant.Ignore("type", "code_28", "User storage unlocked once after boot."),
            Variant.Ignore("type", "code_29", "User stopped, which the shutdown event already covers."),
            Variant.Ignore("type", "code_30", "App-internal content label without its value."),
            Variant.Ignore("type", "code_31", "A background component ran.")
        ],
        [],
        [new("usage", "type")]);
}
