using System.Text;
using System.Collections.Concurrent;
using RedrainCast.Receive.Core;
using RedrainCast.Receive.Media;
using Xunit;

namespace RedrainCast.Receive.Audio.Tests;

public sealed class AudioOnlyPlaybackTests
{
    [Fact]
    public async Task DiagnosticNotificationsDoNotWaitForTheOrderedStatusSink()
    {
        if (!OperatingSystem.IsWindows()) return;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var orderedCalls = 0;
        var messages = new ConcurrentQueue<string>();
        var playback = new AudioOnlyPlayback("raw", () => ValueTask.CompletedTask, _ =>
        {
            Interlocked.Increment(ref orderedCalls);
            return new ValueTask(release.Task);
        }, message =>
        {
            messages.Enqueue(message);
            return ValueTask.CompletedTask;
        });
        try
        {
            var configuration = new Packet(PacketType.StreamConfig, 1, 2, 1, -1, 0,
                Encoding.UTF8.GetBytes("""{"codec":"raw","sampleRate":48000,"channels":2,"sampleFormat":"s16le","csd":[]}"""));
            await playback.ConfigureAsync(configuration, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await playback.PresentAsync(new(PacketType.AudioPacket, 1, 2, 1, 5_000_000, 0,
                new byte[AudioBuffer.TargetFrames * 4]), default);
            var frames = await WasapiOutput.Instances[^1].Writes.Reader.ReadAsync().AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(frames > 0);
            Assert.Equal(0, Volatile.Read(ref orderedCalls));
            Assert.Contains("Audio decoder and WASAPI output initialized (audio only).", messages);
        }
        finally
        {
            release.TrySetResult();
            await playback.DisposeAsync();
        }
    }

    [Fact]
    public async Task AudioInitializesAndSubmitsSourceWithoutVideoAndStopClearsOwnershipOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        var detached = 0;
        var messages = new List<string>();
        var playback = new AudioOnlyPlayback("raw", () =>
        {
            Assert.Equal(1, WasapiOutput.Instances[^1].Disposals);
            detached++;
            return ValueTask.CompletedTask;
        }, message =>
        {
            lock (messages) messages.Add(message);
            return ValueTask.CompletedTask;
        });
        try
        {
            Assert.False((IPlayback)playback is IVideoPlaybackProgress);
            Assert.Null(playback.EnterMediaReader(1));
            var configuration = new Packet(PacketType.StreamConfig, 1, 2, 1, -1, 0,
                Encoding.UTF8.GetBytes("""{"codec":"raw","sampleRate":48000,"channels":2,"sampleFormat":"s16le","csd":[]}"""));
            await playback.ConfigureRecoveryTrackAsync(configuration, false, default);
            var output = WasapiOutput.Instances[^1];
            await playback.PresentAsync(new(PacketType.AudioPacket, 1, 2, 1, 5_000_000, 0,
                new byte[AudioBuffer.TargetFrames * 4]), default);
            Assert.Equal(480, await output.Writes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            await output.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(5_000_000, playback.FirstRecoverySourceAudioPtsUs);
            Assert.Null(playback.DecodedRecoveryKeyPtsUs);
            Assert.Throws<ProtocolException>(() => playback.SetRecoveryKey(5_000_000));
            await Assert.ThrowsAsync<ProtocolException>(async () =>
                await playback.ConfigureAsync(configuration with { Track = 1 }, default));
            playback.BeginSessionStop();
        }
        finally { await playback.DisposeAsync(); }
        await playback.DisposeAsync();
        Assert.Equal(1, detached);
        Assert.Equal(0, WasapiOutput.Instances[^1].WritesAfterDispose);
    }
}
