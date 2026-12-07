using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using RedrainCast.Receive.Media;
using Xunit;

namespace RedrainCast.Receive.Audio.Tests;

public sealed class AudioTelemetryTests
{
    private sealed class Sink : IReceiverMediaTelemetrySink
    {
        public readonly ConcurrentQueue<TelemetryRow> Rows = new();
        public readonly ConcurrentQueue<(uint Generation, ReceiverTelemetryRetirementResource Resource)> Failures = new();
        public readonly TaskCompletionSource OutputCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AudioAttached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? Observe;
        public bool Checkpoint(ReceiverTelemetryCheckpoint checkpoint)
        {
            Observe?.Invoke();
            var row = (TelemetryRow)typeof(ReceiverTelemetryCheckpoint)
                .GetProperty("Row", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(checkpoint)!;
            Rows.Enqueue(row);
            if (row.Stage == 3 && row.Details[0] == (long)ReceiverTelemetryOutputBoundary.CallEnd)
                OutputCompleted.TrySetResult();
            if (row.Stage == 5 && row.Details[0] == (long)ReceiverTelemetryMappingReason.AudioAttach)
                AudioAttached.TrySetResult();
            return true;
        }
        public bool QueueMutation(ReceiverTelemetryQueueMutation mutation) => true;
        public bool FreezeCausal(uint generation, uint triggerTrack, long atNs) { Observe?.Invoke(); return true; }
        public bool RecoveryOperation(uint track, uint generation, long operationId,
            ReceiverTelemetryRecoveryPoint point, ReceiverTelemetryOperationOutcome outcome, long atNs) => true;
        public void ResourceRetirementFailed(uint track, uint generation, long atNs,
            ReceiverTelemetryRetirementResource resource = ReceiverTelemetryRetirementResource.Player)
        {
            Observe?.Invoke(); Assert.Equal(2u, track); Failures.Enqueue((generation, resource));
        }
    }
    private static Packet Configuration(uint generation = 1) => new(PacketType.StreamConfig, 1, 2, generation, 0, 0,
        Encoding.UTF8.GetBytes("""{"codec":"raw","sampleRate":48000,"channels":2,"sampleFormat":"s16le","csd":[]}"""));
    private static Packet Pcm(long pts, int frames, uint generation = 1) =>
        new(PacketType.AudioPacket, 1, 2, generation, pts, 0, new byte[frames * 4]);
    private static Sink Attach(AudioPlayback playback)
    {
        var gates = new[] { "gate", "startGate" }.Select(name => typeof(AudioPlayback)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(playback)!).ToArray();
        var sink = new Sink { Observe = () => Assert.All(gates, gate => Assert.False(Monitor.IsEntered(gate))) };
        playback.AttachTelemetry(sink);
        return sink;
    }

    [Fact]
    public async Task InputTrimAndOutputCheckpointsUseInstalledGenerationOutsideMediaGates()
    {
        await using var playback = new AudioPlayback("raw");
        var sink = Attach(playback);
        await playback.ConfigureAsync(Configuration(2), default, midstream: true);
        playback.SetRecoveryCutoff(10_000);
        await playback.PresentAsync(Pcm(0, AudioBuffer.TargetFrames + 480, 2), default);
        await sink.OutputCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        WasapiOutput.Instances[^1].Consume();
        await sink.AudioAttached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var rows = sink.Rows.ToArray();
        Assert.All(rows, row => Assert.Equal((11, 2, 2), (row.Kind, row.Track, row.Generation)));
        var input = Assert.Single(rows, row => row.Stage == 4);
        Assert.Equal(15, input.Details.Count);
        var trim = Assert.Single(rows, row => row.Stage == 7);
        Assert.Equal(new long[] { 1, 0, 10_000, 10_000, -1, AudioBuffer.TargetFrames + 480, AudioBuffer.TargetFrames },
            trim.Details);
        var begin = rows.First(row => row.Stage == 3 && row.Details[0] == (long)ReceiverTelemetryOutputBoundary.CallBegin);
        var end = rows.First(row => row.Stage == 3 && row.Details[0] == (long)ReceiverTelemetryOutputBoundary.CallEnd);
        Assert.Equal(20, begin.Details.Count);
        Assert.Equal(2, begin.Details[2]);
        Assert.Equal(begin.Details[1], end.Details[1]);
        Assert.True(end.AtNs >= begin.AtNs);
        Assert.Equal(480, end.Details[12]);
        Assert.Equal(-1, end.Details[13]);
        Assert.All(rows.Where(row => row.Stage == 5), row =>
        {
            Assert.Equal(20, row.Details.Count);
            Assert.Equal(-1, row.Details[1]);
            Assert.Equal(long.MinValue, row.Details[17]);
            Assert.Equal(long.MinValue, row.Details[18]);
        });
        Assert.Contains(rows, row => row.Stage == 1 && row.Details.Count == 17);
        Assert.Contains(rows, row => row.Stage == 6 && row.Details.Count == 13 && row.Details[5] == long.MinValue);
    }

    [Fact]
    public async Task CausalFreezeCapturesTheCurrentNativeWrite()
    {
        var playback = new AudioPlayback("raw");
        var collectorType = typeof(IReceiverMediaTelemetrySink).Assembly.GetType(
            "RedrainCast.Receive.Core.ReceiverTelemetryCollector", throwOnError: true)!;
        var collector = collectorType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single().Invoke([null, null]);
        var sink = (IReceiverMediaTelemetrySink)collector;
        playback.AttachTelemetry(sink);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.Writing = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        await playback.PresentAsync(Pcm(0, AudioBuffer.TargetFrames), default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var atNs = (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency);
            playback.FreezeCausal(1, 1, atNs);
            var payload = (byte[])collectorType.GetMethod("Publish")!.Invoke(collector, [false])!;
            var batch = SessionTelemetryV2.Parse(payload, TelemetryEndpoint.Receiver, true);
            Assert.Contains(batch.Events, row => row.Stage == 3 &&
                row.Details[0] == (long)ReceiverTelemetryOutputBoundary.CallBegin);
        }
        finally
        {
            release.TrySetResult();
            await playback.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task OutputAndDecoderRetirementFailuresBothSurviveCleanupAndFenceTheirResources()
    {
        var playback = new AudioPlayback("raw");
        var sink = Attach(playback);
        await playback.ConfigureAsync(Configuration(3), default);
        var output = WasapiOutput.Instances[^1];
        var decoder = AudioDecoder.Instances[^1];
        var outputFailure = new IOException("output retirement");
        var decoderFailure = new IOException("decoder retirement");
        output.DisposalFailure = outputFailure;
        decoder.DisposalFailure = decoderFailure;
        var error = await Assert.ThrowsAsync<AggregateException>(() => playback.DisposeAsync().AsTask());
        Assert.Contains(outputFailure, error.Flatten().InnerExceptions);
        Assert.Contains(decoderFailure, error.Flatten().InnerExceptions);
        Assert.Contains((3u, ReceiverTelemetryRetirementResource.Output), sink.Failures);
        Assert.Contains((3u, ReceiverTelemetryRetirementResource.Decoder), sink.Failures);
        Assert.Equal(1, output.Disposals);
        Assert.Equal(1, decoder.Disposals);
        Assert.Equal(1, AudioRegulator.Instances[^1].Disposals);
    }

    [Fact]
    public async Task MidstreamDetachedFailureStopsReplacementAndPreservesTheRetiredGeneration()
    {
        var playback = new AudioPlayback("raw");
        var sink = Attach(playback);
        await playback.ConfigureAsync(Configuration(1), default);
        var retired = WasapiOutput.Instances[^1];
        var failure = new IOException("old output");
        retired.DisposalFailure = failure;
        var outputs = WasapiOutput.Instances.Count;
        var error = await Assert.ThrowsAsync<IOException>(() => playback.ConfigureAsync(Configuration(2), default, true).AsTask());
        Assert.Same(failure, error);
        Assert.Equal(outputs, WasapiOutput.Instances.Count);
        Assert.Contains((1u, ReceiverTelemetryRetirementResource.Output), sink.Failures);
        await playback.DisposeAsync();
        Assert.Equal(1, retired.Disposals);
    }

    [Fact]
    public async Task AudioOnlyRetirementAndDetachFailuresPreserveBothExceptionsOutsideWrapperGate()
    {
        var outputFailure = new IOException("audio-only output retirement");
        var detachFailure = new IOException("audio-only detach");
        var playback = new AudioOnlyPlayback("raw", () => ValueTask.FromException(detachFailure),
            _ => ValueTask.CompletedTask);
        var gate = typeof(AudioOnlyPlayback).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(playback)!;
        var sink = new Sink { Observe = () => Assert.False(Monitor.IsEntered(gate)) };
        playback.AttachTelemetry(sink);
        await playback.ConfigureAsync(Configuration(), default);
        WasapiOutput.Instances[^1].DisposalFailure = outputFailure;
        var error = await Assert.ThrowsAsync<AggregateException>(() => playback.DisposeAsync().AsTask());
        Assert.Contains(outputFailure, error.Flatten().InnerExceptions);
        Assert.Contains(detachFailure, error.Flatten().InnerExceptions);
        Assert.Contains((1u, ReceiverTelemetryRetirementResource.Output), sink.Failures);
        Assert.Contains((1u, ReceiverTelemetryRetirementResource.Player), sink.Failures);
    }

    [Fact]
    public async Task OutputWorkerFailureIsNotMaskedByItsNativeStopFailure()
    {
        var playback = new AudioPlayback("raw");
        var sink = Attach(playback);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(0, AudioBuffer.TargetFrames), default);
        await output.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var workerFailure = new IOException("native position failure");
        var stopFailure = new IOException("native stop failure");
        output.StopFailure = stopFailure;
        output.ReadingPosition = () => { playback.StopSession(); throw workerFailure; };
        output.Consume();
        await output.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsAsync<AggregateException>(() => playback.DisposeAsync().AsTask());
        Assert.Contains(workerFailure, error.Flatten().InnerExceptions);
        Assert.Contains(stopFailure, error.Flatten().InnerExceptions);
        Assert.NotEmpty(sink.Failures);
        Assert.Equal(1, output.Disposals);
    }
}
