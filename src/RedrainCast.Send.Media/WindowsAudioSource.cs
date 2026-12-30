using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using RedrainCast.Send.Core;
using RedrainCast.Media;

namespace RedrainCast.Send.Media;

public sealed class WindowsAudioSource : IAudioSource, IWindowsSenderTimingSource
{
    private readonly CancellationTokenSource lifetime = new();
    private RenderMuteLease? mute;
    private Exception? failure;
    private Exception? shutdownFailure;
    private Task? worker;
    private readonly FFmpegAudioEncoder? encoder;
    private readonly CaptureAudioEpoch? captureEvidence;
    private bool started, disposed;
    public JsonNode Configuration => encoder?.Configuration.DeepClone() ?? JsonData.Object(("codec", "raw"), ("sampleRate", 48000), ("channels", 2),
        ("csd", JsonData.Value(Array.Empty<string>())), ("sampleFormat", "s16le"));

    public WindowsAudioSource(string codec = "raw", int bitrate = 128000) : this(codec, bitrate, false) { }

    public void EnableWindowsEstimatedTiming()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (started) throw new InvalidOperationException("Selected timing must be enabled before capture.");
        encoder?.EnableWindowsEstimatedTiming();
    }

    internal WindowsAudioSource(string codec, int bitrate, bool collectCaptureEvidence)
    {
        if (codec is not ("raw" or "aac" or "opus")) throw new ArgumentException("Choose PCM, AAC or Opus.", nameof(codec));
        if (collectCaptureEvidence && codec == "raw")
            throw new ArgumentException("Diagnostic framing requires a compressed encoder.", nameof(codec));
        if (collectCaptureEvidence) captureEvidence = new();
        if (codec != "raw") encoder = new(codec, bitrate, collectCaptureEvidence, processLoopbackSampleClock: true);
    }

    public void BeginTransmission()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Volatile.Read(ref mute) != null) throw new InvalidOperationException("Audio transmission already started.");
        var lease = new RenderMuteLease(error => Interlocked.CompareExchange(ref failure, error, null));
        Volatile.Write(ref mute, lease);
        if (Volatile.Read(ref failure) is { } setupFailure) throw setupFailure;
    }

    public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (started) throw new InvalidOperationException("Audio capture cannot be reused.");
        started = true;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var queue = new AudioQueue(1024 * 1024);
        var signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(100) { SingleReader = true, SingleWriter = true });
        worker = CaptureAsync(queue, signals.Writer, linked.Token);
        try
        {
            await foreach (var _ in signals.Reader.ReadAllAsync(linked.Token))
            {
                var packet = queue.Dequeue();
                if (encoder is null) yield return packet;
                else foreach (var encoded in encoder.Encode(packet)) yield return encoded;
            }
            await worker;
        }
        finally { linked.Cancel(); await worker; }
    }

    private async Task CaptureAsync(AudioQueue queue, ChannelWriter<bool> signals, CancellationToken token)
    {
        Exception? error = null;
        try
        {
            await AudioCaptureThread.RunAsync(Capture, token, () => new AudioInterop.AudioApartment(),
                () => new MediaThreadScheduling(MediaThreadTask.Audio, null),
                caught => Interlocked.CompareExchange(ref shutdownFailure, caught, null)).ConfigureAwait(false);
        }
        catch (Exception caught) { error = caught; }
        finally
        {
            captureEvidence?.Retire(error is null ? "capture stopped" : "capture failed");
            signals.TryComplete(error);
        }

        void Capture(CancellationToken token)
        {
            using var activation = CancellationTokenSource.CreateLinkedTokenSource(token);
            activation.CancelAfter(TimeSpan.FromSeconds(10));
            // Activation may await internally; the native capture lifetime stays on this MTA thread.
            using var client = AudioInterop.ActivateLoopbackAsync(activation.Token).GetAwaiter().GetResult();
            using var ready = new EventWaitHandle(false, EventResetMode.AutoReset);
            using var capture = AudioInterop.InitializeCapture(client, ready);
            AudioInterop.Start(client);
            Exception? captureError = null;
            try
            {
                WaitHandle[] waits = [ready, token.WaitHandle];
                RenderMuteLease? observedMute = null;
                var first = true;
                var progress = System.Diagnostics.Stopwatch.GetTimestamp();
                long previousPts = -1;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref failure) is { } captureFailure) throw captureFailure;
                    var currentMute = Volatile.Read(ref mute);
                    if (currentMute != null && !ReferenceEquals(currentMute, observedMute))
                    {
                        observedMute = currentMute;
                        waits = [ready, token.WaitHandle, currentMute.Changes];
                    }
                    WaitHandle.WaitAny(waits, 100);
                    token.ThrowIfCancellationRequested();
                    observedMute?.ApplyPendingMutes();
                    while (AudioInterop.PacketSize(capture) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        var packet = AudioInterop.ReadProcessLoopbackPacket(capture, first, captureEvidence);
                        if (packet.PtsUs < previousPts)
                            throw new IOException($"AUDIO_FAILED: process loopback capture clock moved backwards: previousPtsUs={previousPts}, ptsUs={packet.PtsUs}.");
                        previousPts = packet.PtsUs;
                        first = false;
                        queue.Enqueue(packet);
                        if (!signals.TryWrite(true)) throw new IOException("CONGESTION: audio consumer is not keeping up.");
                        progress = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(progress) > TimeSpan.FromSeconds(10))
                        throw new TimeoutException("AUDIO_FAILED: WASAPI supplied no audio buffers, including captured silence, for 10 seconds.");
                }
            }
            catch (Exception caught) { captureError = caught; throw; }
            finally
            {
                try { AudioInterop.Stop(client); }
                catch (Exception stopError)
                {
                    Interlocked.CompareExchange(ref shutdownFailure, stopError, null);
                    if (captureError is not null) throw new AggregateException(captureError, stopError);
                    throw;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        captureEvidence?.Retire("source disposed");
        lifetime.Cancel();
        var failures = new List<Exception>();
        try { if (worker != null) await worker; }
        catch (Exception error) { failures.Add(error); }
        if (Volatile.Read(ref shutdownFailure) is { } stopFailure) failures.Add(stopFailure);
        try { mute?.Dispose(); }
        catch (Exception error) { failures.Add(error); }
        finally { encoder?.Dispose(); lifetime.Dispose(); }
        if (failures.Count > 0) throw new AggregateException("Audio shutdown/restoration failed; check Windows mute settings.", failures);
    }

    public static async Task<string> ProbeAsync(CancellationToken token)
    {
        var outputs = RenderMuteLease.ProbeBindings();
        await using var source = new WindowsAudioSource();
        var count = 0;
        await foreach (var packet in source.ReadPacketsAsync(token))
        {
            if (packet.Data.Length % 4 != 0 || packet.PtsUs < 0) throw new IOException("Invalid captured PCM.");
            if (++count == 10) break;
        }
        return $"WASAPI process loopback: {count} real 48 kHz stereo s16le packets, including captured silence; {outputs} output mute controls/callback bindings checked read-only; simulated volume/auto-unmute notifications pass. No output muting, recording or network transmission.";
    }
}
