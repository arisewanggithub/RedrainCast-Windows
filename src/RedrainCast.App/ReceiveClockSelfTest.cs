using System.Net;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;

namespace RedrainCast.App;

public sealed partial class MainWindow
{
    private ReceiverClockTestDiagnostics? receiverClockTestDiagnostics;

    internal async Task RunReceiveClockSelfTestAsync(string directory, IPAddress address, int port, int seconds)
    {
        if (!isolated || port is < 1 or > 65535 || seconds is < 30 or > 300)
            throw new ArgumentException("Clock receive tests require isolation, an explicit port, and 30..300 seconds.");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "receive-clock.jsonl");
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, useAsync: true);
        var observations = new ReceiverClockTestDiagnostics();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            if (video.TestVideoClock is { } state) observations.ObserveClock(state);
            observations.SampleEvidence();
        };
        var negotiations = 0;
        var proofs = 0;
        var followed = false;
        string? selectedProfile = null;
        string? failure = null;
        Task? writer = null;
        try
        {
            await StopReceiverAsync();
            receiverClockTestDiagnostics = observations;
            video.ClockTestDiagnostics = observations;
            await StartReceiverAsync(port, address);
            if (receiver is null) throw new IOException("Isolated clock listener could not start.");
            // This local marker contains no endpoint, peer identity, wire session ID, PTS, or payload.
            await WriteAsync(JsonData.Object(("kind", "listening"), ("schema", 2),
                ("durationSeconds", seconds), ("clockSampleMilliseconds", 100), ("liveImpairment", "none")));
            writer = DrainAsync();
            timer.Start();
            var deadline = Task.Delay(TimeSpan.FromSeconds(seconds), lifetime.Token);
            var completed = await Task.WhenAny(deadline, writer);
            await completed;
            if (completed == writer) throw new IOException("Clock diagnostic writer stopped before test completion.");
        }
        catch (Exception error)
        {
            failure = error.GetType().Name;
            Report(error);
        }
        finally
        {
            timer.Stop();
            try { await StopReceiverAsync(); }
            catch (Exception error)
            {
                failure = error.GetType().Name;
                Report(error);
            }
            video.ClockTestDiagnostics = null;
            receiverClockTestDiagnostics = null;
            observations.SampleEvidence(force: true);
            observations.Complete();
        }
        await (writer ?? DrainAsync());
        var passed = ReceiverClockTestDiagnostics.Passed(failure, negotiations, proofs,
            selectedProfile, observations.AudioLedPresentationObserved, observations.Dropped);
        await WriteAsync(JsonData.Object(("kind", "finished"), ("passed", passed),
            ("failureType", failure), ("negotiations", negotiations), ("publishedVideoComplete", proofs),
            ("followingObserved", followed), ("dropped", observations.Dropped),
            ("followingPresentationObserved", observations.AudioLedPresentationObserved),
            ("castScope", "exactly one accepted cast; multiple accepted casts fail this summary"),
            ("transitionCoverage", "initial plus 100ms samples; shorter transitions can be missed"),
            ("proofMeaning", "current-owner COMPLETE application write accepted; not peer receipt or scanout"),
            ("liveImpairment", "none")));
        Environment.ExitCode = passed ? 0 : 1;

        async Task DrainAsync()
        {
            await foreach (var observation in observations.ReadAllAsync().ConfigureAwait(false))
            {
                if (observation.Kind == ReceiverClockTestEventKind.Negotiated)
                {
                    negotiations++;
                    selectedProfile = observation.Profile;
                }
                if (observation.Kind == ReceiverClockTestEventKind.PublishedVideoComplete) proofs++;
                if (observation.ClockState == VideoClockStatus.FollowingAudio) followed = true;
                await WriteAsync(JsonData.Object(("kind", observation.Kind.ToString()),
                    ("elapsedMilliseconds", observation.ElapsedMilliseconds), ("profile", observation.Profile),
                    ("selectedVersion", observation.SelectedVersion), ("videoClockVersion", observation.VideoClockVersion),
                    ("estimatedVersion", observation.EstimatedVersion), ("recoveryVersion", observation.RecoveryVersion),
                    ("windowsEstimatedVersion", observation.WindowsEstimatedVersion),
                    ("audioCodec", observation.AudioCodec),
                    ("clockState", observation.ClockState?.ToString()), ("track", observation.Track),
                    ("generation", observation.Generation), ("incarnation", observation.Incarnation),
                    ("evidence", ClockEvidenceJson(observation.Evidence))));
            }

        }

        async Task WriteAsync(JsonNode row)
        {
            await output.WriteAsync(JsonData.Bytes(row));
            await output.WriteAsync("\n"u8.ToArray());
            await output.FlushAsync();
        }
    }

    private static JsonNode? ClockEvidenceJson(ClockTestEvidence? value)
    {
        if (value is null) return null;
        var audio = value.Audio;
        var video = value.Video;
        return JsonData.Object(
            ("audio", audio is null ? null : JsonData.Object(("atMilliseconds", audio.AtMilliseconds),
                ("reason", audio.Reason.ToString()), ("region", audio.Region.ToString()),
                ("nativeIssues", audio.NativeIssues?.ToString()), ("nativeSampleMatches", audio.NativeSampleMatches),
                ("nativeAgeUs", audio.NativeAgeUs), ("nativeProgressGapMs", audio.NativeProgressGapMs),
                ("publishedAgeUs", audio.PublishedAgeUs), ("nativeAdvanceFrames", audio.NativeAdvanceFrames),
                ("contentAdvanceFrames", audio.ContentAdvanceFrames), ("epochActive", audio.EpochActive),
                ("outputLoopGapMs", audio.OutputLoopGapMs))),
            ("video", video is null ? null : JsonData.Object(("atMilliseconds", video.AtMilliseconds),
                ("reason", video.Reason.ToString()), ("publishedAgeUs", video.PublishedAgeUs),
                ("videoLeadUs", video.VideoLeadUs), ("due", video.Due))),
            ("audioCounts", JsonData.Array(value.AudioCounts, item =>
                JsonData.Object(("reason", item.Reason), ("count", item.Count)))),
            ("videoCounts", JsonData.Array(value.VideoCounts, item =>
                JsonData.Object(("reason", item.Reason), ("count", item.Count)))),
            ("nativeCounts", JsonData.Array(value.NativeCounts, item =>
                JsonData.Object(("reason", item.Reason), ("count", item.Count)))),
            ("regionCounts", JsonData.Array(value.RegionCounts, item =>
                JsonData.Object(("reason", item.Reason), ("count", item.Count)))));
    }
}
