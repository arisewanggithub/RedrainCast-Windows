using Xunit;

namespace RedrainCast.Tests;

public sealed class ReceiverPlaybackOwnershipTests
{
    [Fact]
    public void ScheduledTracksCaptureAnIndependentPlaybackReference()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "ReceiverServer.cs.txt"));
        Assert.Contains("var workerPlayback = playback;", source);
        Assert.Contains("TrackThread.Run(() => PumpAsync(workerPlayback, trackState, track))", source);
        Assert.Contains("watchdog = WatchdogAsync(workerPlayback)", source);
        Assert.DoesNotContain("TrackThread.Run(() => PumpAsync(playback,", source);
        var capture = source.IndexOf("retirePlayback = () => RetirePlaybackAsync(playbackForMedia);", StringComparison.Ordinal);
        Assert.True(capture >= 0, "Retirement must capture the installed media playback reference.");
        Assert.DoesNotContain("playbackForMedia =", source[(capture + 1)..]);
        Assert.True(source.IndexOf("var workerPlayback = playback;", StringComparison.Ordinal) > capture);

        var stop = source.IndexOf("case PacketType.Stop:", StringComparison.Ordinal);
        Assert.True(stop >= 0, "The stop path must retain native retirement ownership.");
        var clear = source.IndexOf("playback = null;", stop, StringComparison.Ordinal);
        Assert.True(clear > stop, "Stop must clear only its local playback reference.");
        var retire = source.IndexOf("playbackRetirement = BeginNativeRetirement();", clear, StringComparison.Ordinal);
        Assert.True(retire > clear, "Stop must use the shared native retirement task.");
        Assert.Contains("if (retirePlayback is null) retirePlayback = () => RetirePlaybackAsync(playback);", source);

        var begin = source.IndexOf("private Task BeginNativeRetirement()", StringComparison.Ordinal);
        Assert.True(begin >= 0, "Native retirement must have a shared gated entry point.");
        var end = source.IndexOf("private async Task AwaitTerminalRetirementAsync(", begin, StringComparison.Ordinal);
        Assert.True(end > begin, "The native retirement entry point must be bounded.");
        var retirement = source[begin..end];
        Assert.Contains("lock (nativeRetirementGate)", retirement);
        Assert.Contains("return nativeRetirement ??= Task.Run(async () =>", retirement);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(retirement, @"await retirePlayback\(\);"));
        var settled = retirement.IndexOf("await startupSettled.Task;", StringComparison.Ordinal);
        var cancelled = retirement.IndexOf("await cancellationWork;", StringComparison.Ordinal);
        var disposed = retirement.IndexOf("await retirePlayback();", StringComparison.Ordinal);
        var released = retirement.IndexOf("retirementFence.ResourceRetired();", StringComparison.Ordinal);
        Assert.True(settled >= 0 && cancelled > settled && disposed > cancelled && released > disposed,
            "The single shared retirement task must wait for startup/cancellation and disposal before releasing ownership.");
        Assert.Contains("retirementFence.ResourceFailed();", retirement);
    }
}
