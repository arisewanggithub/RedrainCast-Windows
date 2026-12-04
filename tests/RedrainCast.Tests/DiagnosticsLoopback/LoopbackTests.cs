using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using RedrainCast.Send.Media;
using Xunit;

namespace RedrainCast.Tests;

public sealed class LoopbackTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoopbackCompletesV4TracksAndAcknowledgesStop(bool audioEnabled)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var statuses = new ConcurrentQueue<string>();
        var video = new Video();
        var audio = audioEnabled ? new Audio() : null;
        var count = await MediaDiagnostics.LoopbackAsync(video,
            new CaptureSettings(MaxSize: 640, MaxFps: 30, EnableAudio: audioEnabled, AudioCodec: "raw"),
            statuses.Enqueue, timeout.Token, audio);

        Assert.True(count >= 10);
        Assert.Contains(statuses, status => status.StartsWith("Recovery COMPLETE: track=1", StringComparison.Ordinal));
        if (audioEnabled)
        {
            Assert.True(audio!.Started);
            Assert.Contains(statuses, status => status.StartsWith("Recovery COMPLETE: track=2", StringComparison.Ordinal));
        }
        Assert.True(video.Disposed);
        if (audio is not null) Assert.True(audio.Disposed);
    }

    private static long NowUs() =>
        (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);

    private sealed class Video : IRecoverableVideoSource
    {
        private readonly byte[] data;
        private readonly byte[] configuration;
        public Video()
        {
            using var fixture = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "synthetic-h264.json")));
            var frame = fixture.RootElement.GetProperty("generations")[0].GetProperty("frames")[0];
            data = Convert.FromBase64String(frame.GetProperty("data").GetString()!);
            configuration = Convert.FromBase64String(frame.GetProperty("configuration").GetString()!);
        }
        public bool SupportsStreamRecovery => true;
        public string EncoderName => "Synthetic";
        public int Width => 320;
        public int Height => 192;
        public bool Disposed { get; private set; }
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                yield return new(data, NowUs(), configuration);
                await Task.Delay(20, token);
            }
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class Audio : IAudioSource
    {
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public JsonNode Configuration => JsonData.Object(("codec", "raw"), ("sampleRate", 48000),
            ("channels", 2), ("sampleFormat", "s16le"), ("csd", JsonData.Value(Array.Empty<string>())));
        public void BeginTransmission() => Started = true;
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                yield return new(new byte[1920], NowUs());
                await Task.Delay(10, token);
            }
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
