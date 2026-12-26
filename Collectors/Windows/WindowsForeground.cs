using System.Text.Json;
using System.Threading.Channels;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Schemas;
using System.Text.Json.Serialization;

namespace Orisumi.Collectors.Windows;

internal static class WindowsForeground
{
    internal static readonly Collector Collector = new("windows", typeof(WindowsForeground).Assembly);

    internal static async Task<int> Run(string store, int? seconds, bool windows, bool input, int threshold, MediaOptions options, CancellationToken cancellation)
    {
        using var lifetime = new CaptureLifetime(cancellation);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        if (seconds is { } duration) stop.CancelAfter(TimeSpan.FromSeconds(duration));
        var config = new CaptureConfig(threshold * 1000L, windows, input,
            options.Microphone, options.AudioOutput, options.Camera, Environment.IsPrivilegedProcess);
        using var writer = new SegmentStreamWriter(store, DesktopSchema.For("windows"), Collector.Identity,
            configJson: JsonSerializer.Serialize(config, CaptureJson.Default.CaptureConfig));
        var batches = Channel.CreateUnbounded<Batch>(new() { SingleReader = true, SingleWriter = true });
        var thread = new Thread(() =>
        {
            try
            {
                using var source = new DesktopSource();
                var media = new MediaSource(source, options);
                var observations = new WindowsObservations(source, windows, threshold * 1000L, input, media, options);
                source.ReadStatus = observations.ReadStatus;
                source.ProcessStatus = observations.ReadProcessStatus;
                source.ForgetFailures = observations.ForgetProcessFailures;
                new DesktopLoop(source, observations, media, windows, input, batch => batches.Writer.TryWrite(batch)).Run(stop.Token);
                batches.Writer.Complete();
            }
            catch (Exception error) { batches.Writer.Complete(error); }
        }) { Name = "Windows observation" };
        thread.Start();
        try
        {
            await foreach (var batch in batches.Reader.ReadAllAsync()) batch.Commit(writer);
            writer.Stop();
            return 0;
        }
        catch (Exception error)
        {
            writer.Stop(error);
            Console.Error.WriteLine($"orisumi: Windows foreground capture failed: {error.Message}");
            return 1;
        }
        finally { stop.Cancel(); thread.Join(); }
    }
}

internal sealed record CaptureConfig(long AfkThresholdMs, bool Windows, bool Input, bool Microphone, bool AudioOutput, bool Camera, bool Elevated);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CaptureConfig))]
internal sealed partial class CaptureJson : JsonSerializerContext;
