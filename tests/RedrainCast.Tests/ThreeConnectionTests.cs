using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RedrainCast.Receive.Core;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Tests;

public sealed class ThreeConnectionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ActualSenderAndReceiverExchangeTracksAndAcknowledgeStop(bool audioEnabled, bool receiverStops)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        var playback = new Playback(audioEnabled);
        var notices = new ConcurrentQueue<ReceiverNotice>();
        await using var receiver = new ReceiverServer("Integration receiver", playback, notices.Enqueue, 0, IPAddress.Loopback);
        receiver.Start(false);
        var video = new Video();
        var audio = audioEnabled ? new Audio() : null;
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback, receiver.Port, "Integration receiver", false),
            new(EnableAudio: audioEnabled, AudioCodec: "raw"), video, _ => { }, stop.Token, audio);
        if (await Task.WhenAny(playback.Presented.Task, run).WaitAsync(timeout.Token) == run)
        {
            await run;
            throw new IOException("Cast ended before both enabled tracks produced output.");
        }
        Assert.True(receiver.IsBusy);
        Assert.Equal(audioEnabled ? new[] { 1u, 2u } : [1u], playback.Tracks.Distinct().Order().ToArray());
        if (receiverStops) await receiver.DisconnectAsync().WaitAsync(timeout.Token);
        else stop.Cancel();
        await run.WaitAsync(timeout.Token);
        while (receiver.IsBusy) await Task.Delay(10, timeout.Token);
        Assert.True(playback.Disposed);
        Assert.True(video.Disposed);
        if (audio is not null) { Assert.True(audio.Disposed); Assert.False(audio.Muted); }
        Assert.DoesNotContain(notices, notice => notice.State is "PROTOCOL" or "INTERNAL" or "Cleanup failed");
    }

    [Fact]
    public async Task ReceiverCanStopAudioOnlyAndKeepListening()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var playback = new Playback(audio: true, video: false);
        await using var receiver = new ReceiverServer("Integration receiver", playback, _ => { }, 0, IPAddress.Loopback);
        receiver.Start(false);
        var audio = new Audio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback, receiver.Port, "Integration receiver", false),
            new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
            null, _ => { }, timeout.Token, audio);

        if (await Task.WhenAny(playback.Presented.Task, run).WaitAsync(timeout.Token) == run)
        {
            await run;
            throw new IOException("Audio-only cast ended before output.");
        }
        Assert.Equal(new[] { 2u }, playback.Tracks.Distinct().ToArray());
        Assert.True(receiver.IsBusy);
        await receiver.DisconnectAsync().WaitAsync(timeout.Token);
        await run.WaitAsync(timeout.Token);
        Assert.True(playback.Disposed);
        Assert.True(audio.Disposed);
        Assert.False(audio.Muted);
        using var probe = new TcpClient();
        await probe.ConnectAsync(IPAddress.Loopback, receiver.Port, timeout.Token);
    }

    private sealed class Playback(bool audio, bool video = true) : IPlaybackFactory, IStreamRecoveryPlayback
    {
        public string Description => "Synthetic three-connection integration test";
        public bool SupportsStreamRecovery => true;
        public bool SupportsIndependentVideoClock => true;
        public bool SupportsAudioOnly => true;
        public ConcurrentBag<uint> Tracks { get; } = [];
        public TaskCompletionSource Presented { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public long? DecodedRecoveryKeyPtsUs { get; private set; }
        public long? FirstRecoverySourceAudioPtsUs { get; private set; }
        public long? PresentedRecoveryKeyPtsUs { get; private set; }
        public long? PresentedRecoverySourceAudioPtsUs => FirstRecoverySourceAudioPtsUs;
        private long key;
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IPlayback>(this);
        public ValueTask ConfigureAsync(Packet configuration, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token) =>
            ValueTask.CompletedTask;
        public ValueTask ConfigureRecoveryAsync(Packet video, Packet? sound, bool midstream, CancellationToken token) =>
            ValueTask.CompletedTask;
        public void SetRecoveryKey(long keyPtsUs) => key = keyPtsUs;
        public void SetAudioRecoveryCutoff(long cutoffPtsUs) { }
        public ValueTask PresentAsync(Packet media, CancellationToken cancellationToken)
        {
            if (media.Track == 1)
            {
                DecodedRecoveryKeyPtsUs = key;
                if ((media.Flags & 1) != 0) PresentedRecoveryKeyPtsUs = media.PtsUs;
            }
            else FirstRecoverySourceAudioPtsUs ??= media.PtsUs;
            Tracks.Add(media.Track);
            if ((!video || Tracks.Contains(1u)) && (!audio || Tracks.Contains(2u))) Presented.TrySetResult();
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
        public ValueTask RetireRecoveryTrackAsync(uint track) => ValueTask.CompletedTask;
    }

    private sealed class Video : IRecoverableVideoSource
    {
        private readonly JsonElement generation;
        public Video()
        {
            using var fixture = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(AppContext.BaseDirectory, "fixtures", "synthetic-h264.json")));
            generation = fixture.RootElement.GetProperty("generations")[0].Clone();
        }
        public string EncoderName => "Synthetic test";
        public bool SupportsStreamRecovery => true;
        public int Width => generation.GetProperty("width").GetInt32();
        public int Height => generation.GetProperty("height").GetInt32();
        public bool Disposed { get; private set; }
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            var frame = generation.GetProperty("frames")[0];
            var data = Convert.FromBase64String(frame.GetProperty("data").GetString()!);
            var configuration = Convert.FromBase64String(frame.GetProperty("configuration").GetString()!);
            while (true)
            {
                yield return new(data, Timestamp(), configuration);
                await Task.Delay(20, token);
            }
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class Audio : IAudioSource
    {
        public bool Muted { get; private set; }
        public bool Disposed { get; private set; }
        public System.Text.Json.Nodes.JsonNode Configuration => RedrainCast.Protocol.JsonData.Object(
            ("codec", "raw"), ("sampleRate", 48000), ("channels", 2),
            ("csd", RedrainCast.Protocol.JsonData.Value(Array.Empty<string>())), ("sampleFormat", "s16le"));
        public void BeginTransmission() => Muted = true;
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            while (true)
            {
                yield return new(new byte[1920], Timestamp());
                await Task.Delay(10, token);
            }
        }
        public ValueTask DisposeAsync() { Disposed = true; Muted = false; return ValueTask.CompletedTask; }
    }

    private static long Timestamp() => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
}
