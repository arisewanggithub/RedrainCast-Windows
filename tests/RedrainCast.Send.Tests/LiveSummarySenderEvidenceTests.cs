using System.Collections.Immutable;
using System.Text.Json;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class LiveSummarySenderEvidenceTests
{
    private static LiveSummaryAudioSnapshot Audio(long id, long at, long? silence = 0,
        string clock = "clock", long epoch = 1, LiveSummaryNativeRead? native = null) =>
        new(clock, "audio", epoch, 1, id, at, 48000, LiveSummaryAudioMode.PlaybackOutput,
            new(silence, 0, null, 0), native);

    [Fact]
    public void SourceBaselineMustBePostAttachAndSameClockAndRepeatedReadsDoNotConsumeDeltas()
    {
        var aggregator = new LiveSummarySenderAudioAggregator("clock", 100);
        Assert.Null(aggregator.Observe(Audio(1, 99, 10)).Audio);
        Assert.Null(aggregator.Observe(Audio(2, 101, 10, "other")).Audio);
        var baseline = aggregator.Observe(Audio(3, 102, 10));
        Assert.Equal(LiveSummaryAudioCoverage.Baseline, baseline.Coverage);
        Assert.Null(baseline.Audio!.Counters.SilenceFrames);
        var next = Audio(6, 120, 15);
        var delta = aggregator.Observe(next);
        Assert.Equal(LiveSummaryAudioCoverage.Delta, delta.Coverage);
        Assert.Equal(102, delta.Audio!.FromNs);
        Assert.Equal(120, delta.Audio.ToNs);
        Assert.Equal(2, delta.Audio.MissedSamples);
        Assert.Equal(5, delta.Audio.Counters.SilenceFrames);
        Assert.Equal(0, delta.Audio.Counters.ZeroWrites);
        Assert.Null(delta.Audio.Counters.DiscardedFrames);
        Assert.Equal(LiveSummaryAudioCoverage.NoNewSample, aggregator.Observe(next).Coverage);
        Assert.Null(aggregator.Observe(next).Audio!.Counters.SilenceFrames);
        Assert.Equal(2, aggregator.Observe(Audio(7, 130, 17)).Audio!.Counters.SilenceFrames);
        Assert.Equal(LiveSummaryAudioCoverage.Discontinuity, aggregator.Observe(Audio(8, 140, 1)).Coverage);
        Assert.Equal(LiveSummaryAudioCoverage.WorkerChanged, aggregator.Observe(Audio(1, 150, 5, epoch: 2)).Coverage);
    }

    [Fact]
    public void NativeReadHasAnIndependentActualReadBaselineAndVirtualDiscardNeverClaimsNativeMetrics()
    {
        var aggregator = new LiveSummarySenderAudioAggregator("clock", 100);
        var first = aggregator.Observe(Audio(1, 110, native: new(99, 10, 0)));
        Assert.False(first.Audio!.NativeAvailable);
        var baseline = aggregator.Observe(Audio(2, 120, native: new(115, 12, 0)));
        Assert.True(baseline.Audio!.NativeAvailable);
        Assert.Null(baseline.Audio.NativeUnderruns);
        var delta = aggregator.Observe(Audio(3, 140, native: new(135, 15, 0)));
        Assert.Equal(3, delta.Audio!.NativeUnderruns);
        Assert.Equal(115, delta.Audio.NativeFromNs);
        Assert.Equal(135, delta.Audio.NativeToNs);
        var reset = aggregator.Observe(Audio(4, 150, native: new(145, 1, 1)));
        Assert.Null(reset.Audio!.NativeUnderruns);
        Assert.Equal(1, reset.Audio.NativeResetsObserved);
        var discard = aggregator.Observe(Audio(5, 160, native: new(155, 20, 1)) with
            { Mode = LiveSummaryAudioMode.VirtualDiscard });
        Assert.False(discard.Audio!.NativeAvailable);
        Assert.Null(discard.Audio.NativeReadNs);
        Assert.Null(discard.Audio.NativeUnderruns);
    }

    [Fact]
    public void ReversedAndOverflowingElapsedTimesAreUnknownInsteadOfClamped()
    {
        var aggregator = new LiveSummarySenderAudioAggregator("clock", long.MinValue);
        Assert.Null(aggregator.Observe(Audio(1, long.MaxValue)).Audio);
        var snapshot = Summary() with
        {
            Queue = new(new(LiveSummaryQueueStatus.Available, "clock", 1, 201, 1, 0, 0), null)
        };
        using var reversed = Parse(new LiveSummarySenderAdapter("capture", "clock", 1, 100).Fit(snapshot));
        var queue = reversed.RootElement.GetProperty("data").GetProperty("queue").GetProperty("video");
        Assert.Equal("201", queue.GetProperty("observedAtNs").GetString());
        Assert.Equal(JsonValueKind.Null, queue.GetProperty("ageNs").ValueKind);
        Assert.Equal(0, queue.GetProperty("entries").GetInt32());
        Assert.Equal(0, queue.GetProperty("bytes").GetInt32());
    }

    [Fact]
    public void ExactByteLimitPrecedesTicketAllocationAndOneSizeFailureCountsOnce()
    {
        var empty = Summary() with { Metrics = [Metric("detail", "")] };
        var initial = new LiveSummarySenderAdapter("capture", "clock", 1, 100).Fit(empty).Record!;
        var padding = 2048 - initial.CopyPayload().Length;
        Assert.True(padding > 0);
        var exact = new LiveSummarySenderAdapter("capture", "clock", 1, 100)
            .Fit(Summary() with { Metrics = [Metric("detail", new string('x', padding))] });
        Assert.Equal(2048, exact.Record!.CopyPayload().Length);
        Assert.False(exact.Record.Complete);
        var adapter = new LiveSummarySenderAdapter("capture", "clock", 1, 100);
        var oversized = adapter.Fit(Summary() with { Metrics = [Metric("detail", new string('x', padding + 1))] });
        Assert.Null(oversized.Record);
        Assert.Equal("oversized_record", oversized.LossReason);
        Assert.Equal(1, adapter.OversizedRecords);
        var following = adapter.Fit(Summary());
        Assert.Equal(1, following.Record!.Sequence);
        using var document = Parse(following);
        Assert.Equal("1", document.RootElement.GetProperty("data").GetProperty("admissionDrops").GetString());
    }

    [Fact]
    public void TrimmingFollowsCategoryOrderWithoutInventingAdmissionLoss()
    {
        var audio = new LiveSummarySenderAudioAggregator("clock", 100).Observe(Audio(1, 200));
        var stages = Enum.GetValues<LiveSummaryVideoStage>()
            .Select(stage => new LiveSummaryStageCounter(stage, long.MaxValue)).ToImmutableArray();
        var video = new LiveSummaryVideoEvidence("clock", 1, 100, 101, 199, 200, true, true,
            0, true, false, 0, false, stages);
        var queues = new LiveSummaryQueues(
            new(LiveSummaryQueueStatus.Available, "clock", 1, 200, 1, 0, 0, null, 1024, 8192),
            new(LiveSummaryQueueStatus.Available, "clock", 1, 200, 2, 0, 0, null, 1024, 8192));
        var anomalies = new LiveSummaryAnomalies(new("clock", LiveSummaryAnomalySource.Audio, "audio", 1, 100, 200),
            [new(LiveSummaryAnomalyReason.SourceError, 150), new(LiveSummaryAnomalyReason.AdmissionDrop, 170)], 0);
        var observed = new HashSet<string>();
        for (var padding = 0; padding <= 1800; padding += 10)
        {
            var adapter = new LiveSummarySenderAdapter("capture", "clock", 1, 100);
            var fit = adapter.Fit(Summary() with
                { Audio = audio, Video = video, Queue = queues, Anomalies = anomalies, Metrics = [Metric("detail", new string('x', padding))] });
            if (fit.Record is null) continue;
            using var document = Parse(fit);
            var data = document.RootElement.GetProperty("data");
            if (data.TryGetProperty("queueSizeOmitted", out _))
            {
                observed.Add("queue");
                Assert.False(data.TryGetProperty("anomalies", out _));
                Assert.Equal(JsonValueKind.Null, data.GetProperty("queue").ValueKind);
            }
            if (data.TryGetProperty("videoSizeOmitted", out _))
            {
                observed.Add("video");
                Assert.True(data.GetProperty("queueSizeOmitted").GetBoolean());
                Assert.True(data.GetProperty("videoTailUnknown").GetBoolean());
            }
            if (data.GetProperty("audioCoverage").GetString() == "size_error")
            {
                observed.Add("audio");
                Assert.True(data.GetProperty("videoSizeOmitted").GetBoolean());
                Assert.Equal(JsonValueKind.Null, data.GetProperty("audio").ValueKind);
                Assert.True(data.GetProperty("audioTailUnknown").GetBoolean());
                Assert.True(data.GetProperty("nativeTailUnknown").GetBoolean());
            }
            Assert.Equal("0", data.GetProperty("admissionDrops").GetString());
            Assert.Null(fit.LossReason);
            Assert.Equal(0, adapter.OversizedRecords);
        }
        Assert.Contains("queue", observed);
        Assert.Contains("video", observed);
        Assert.Contains("audio", observed);
    }

    [Fact]
    public void FinalFieldsRemainUnknownAndAllV1OutputIsIncomplete()
    {
        var adapter = new LiveSummarySenderAdapter("capture", "clock", 1, 100);
        using var periodic = Parse(adapter.Fit(Summary()));
        Assert.False(periodic.RootElement.GetProperty("data").TryGetProperty("audioStopNs", out _));
        var final = adapter.Fit(Summary() with { Final = true });
        Assert.False(final.Record!.Complete);
        using var document = Parse(final);
        var data = document.RootElement.GetProperty("data");
        Assert.Equal(JsonValueKind.Null, data.GetProperty("audioStopNs").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("audioFenceAcknowledged").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("videoProducersPending").ValueKind);
        Assert.Equal("unavailable", data.GetProperty("audioCoverage").GetString());
        var bytes = final.Record.CopyPayload();
        Array.Fill(bytes, (byte)0);
        Assert.NotEqual(bytes, final.Record.CopyPayload());
    }

    [Fact]
    public void AnomalyWindowExamplesAreBoundedAcrossRecordsWithoutInventingProducerSuppression()
    {
        var adapter = new LiveSummarySenderAdapter("capture", "clock", 1, 100);
        var anomalies = new LiveSummaryAnomalies(new("clock", LiveSummaryAnomalySource.System, "system", 1, 100, 200),
            [new(LiveSummaryAnomalyReason.SourceError, 150), new(LiveSummaryAnomalyReason.AdmissionDrop, null)], 7);
        var snapshot = Summary() with { Anomalies = anomalies };
        using var first = Parse(adapter.Fit(snapshot));
        using var second = Parse(adapter.Fit(snapshot));
        Assert.Equal("7", second.RootElement.GetProperty("data").GetProperty("anomalies")
            .GetProperty("suppressedExamples").GetString());
        using var third = Parse(adapter.Fit(snapshot));
        Assert.False(third.RootElement.GetProperty("data").TryGetProperty("anomalies", out _));
        Assert.Equal("0", third.RootElement.GetProperty("data").GetProperty("admissionDrops").GetString());
    }

    [Fact]
    public void ExtensionsCannotReplaceRequiredFieldsOrBypassDepthAndSameClockRules()
    {
        var adapter = new LiveSummarySenderAdapter("capture", "clock", 1, 100);
        Assert.Throws<ArgumentException>(() => adapter.Fit(Summary() with { Metrics = [Metric("audio", "wrong")] }));
        using var deep = JsonDocument.Parse("""{"a":{"b":{"c":{"d":{"e":{"f":{}}}}}}}""");
        Assert.ThrowsAny<JsonException>(() => adapter.Fit(Summary() with { Metrics = [new("detail", deep.RootElement)] }));
        var audio = new LiveSummarySenderAudioAggregator("other", 100).Observe(Audio(1, 200, clock: "other"));
        Assert.Throws<ArgumentException>(() => adapter.Fit(Summary() with { Audio = audio }));
        var afterFailure = adapter.Fit(Summary());
        Assert.Equal(1, afterFailure.Record!.Sequence);
    }

    private static LiveSummarySenderSnapshot Summary() =>
        new(200, false, null, new(LiveSummaryAudioCoverage.Unavailable, null), null, null, true, true, true, 0);
    private static LiveSummaryMetric Metric(string name, string value)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return new(name, document.RootElement);
    }
    private static JsonDocument Parse(LiveSummarySenderFit fit) => JsonDocument.Parse(fit.Record!.CopyPayload());
}
