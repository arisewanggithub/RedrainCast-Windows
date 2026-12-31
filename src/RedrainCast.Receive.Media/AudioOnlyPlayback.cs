using RedrainCast.Receive.Core;

namespace RedrainCast.Receive.Media;

public sealed class AudioOnlyPlayback : IStreamRecoveryPlayback, IReceiverTelemetryPlayback,
    IReceiverTelemetryCausalPlayback
{
    private readonly AudioPlayback audio;
    private IReceiverMediaTelemetrySink? telemetry;
    private readonly PlaybackClock clock = new(audioExpected: true);
    private readonly Func<ValueTask> detach;
    private readonly Func<string, ValueTask> diagnosticStatus;
    private readonly object gate = new();
    private Task? disposal;

    public AudioOnlyPlayback(string codec, Func<ValueTask> detach, Func<string, ValueTask> status,
        Func<string, ValueTask>? diagnosticStatus = null)
    {
        this.detach = detach;
        this.diagnosticStatus = diagnosticStatus ?? status;
        audio = new AudioPlayback(codec, clock);
        audio.ThreadDiagnostic = ThreadDiagnostic;
    }

    public string Diagnostics => audio.Diagnostics;
    public void AttachTelemetry(IReceiverMediaTelemetrySink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        telemetry = sink;
        audio.AttachTelemetry(sink);
    }
    public void FreezeCausal(uint generation, uint triggerTrack, long atNs) =>
        audio.FreezeCausal(generation, triggerTrack, atNs);
    public long? SourcePositionUs => clock.CurrentUs;
    public long? AudioRecoveryPositionUs => clock.AudioRecoveryPositionUs;
    public long? DecodedRecoveryKeyPtsUs => null;
    public long? FirstRecoverySourceAudioPtsUs => audio.FirstRecoverySourcePtsUs;
    public long? PresentedRecoveryKeyPtsUs => null;
    public long? PresentedRecoverySourceAudioPtsUs => audio.PresentedRecoverySourcePtsUs;
    public ValueTask RetireRecoveryTrackAsync(uint track)
    {
        RequireAudio(track);
        return audio.RetireRecoveryAsync();
    }
    public long PlayedAudioFrames => audio.PlayedFrames;
    public AudioStatistics? Statistics => audio.Statistics;
    public bool AffineMediaReaders { get; } =
        MediaLaneScheduling.IsEnabled(Environment.GetEnvironmentVariable("REDRAIN_MEDIA_MMCSS_LANES"));

    public IDisposable? EnterMediaReader(uint track) =>
        MediaLaneScheduling.EnterReader(track, false, true, WasapiOutput.AudioThread, ThreadDiagnostic);
    public IDisposable? EnterTrack(uint track)
    {
        RequireAudio(track);
        return new MediaLaneScheduling("audio_decode", "Audio", WasapiOutput.AudioThread, ThreadDiagnostic);
    }
    private void ThreadDiagnostic(string message) => diagnosticStatus(message).AsTask().GetAwaiter().GetResult();
    private static void RequireAudio(uint track) =>
        JsonObject.Require(track == 2, "Video was not enabled for this audio-only session.");

    public void CheckHealth() => audio.CheckHealth();
    public void CheckTrackHealth(uint track) { RequireAudio(track); audio.CheckHealth(); }
    public void BeginTrackRecovery(uint track) { RequireAudio(track); audio.SuspendForRecovery(); }
    public void BeginSessionStop() => audio.StopSession();
    public void MarkAudioLost() => audio.MarkAudioLost();
    public void SetAudioRecoveryBootstrap(bool initial) => audio.SetRecoveryBootstrap(initial);
    public void SetAudioRecoveryCutoff(long cutoffPtsUs) => audio.SetRecoveryCutoff(cutoffPtsUs);
    public void UpdateEncodedQueueDepth(uint track, int packets) { RequireAudio(track); audio.SetEncodedQueueDepth(packets); }
    public void SetRecoveryKey(long keyPtsUs) =>
        throw new ProtocolException("Video recovery was not enabled for this audio-only session.");

    public ValueTask ConfigureAsync(Packet configuration, CancellationToken token) =>
        ConfigureRecoveryTrackAsync(configuration, false, token);
    public async ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token)
    {
        RequireAudio(configuration.Track);
        await audio.ConfigureAsync(configuration, token, midstream);
        await diagnosticStatus("Audio decoder and WASAPI output initialized (audio only).");
    }
    public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audioConfiguration, bool midstream, CancellationToken token) =>
        throw new ProtocolException("Audio-only playback requires track-local audio configuration.");
    public ValueTask PresentAsync(Packet packet, CancellationToken token)
    {
        RequireAudio(packet.Track);
        return audio.PresentAsync(packet, token);
    }

    public ValueTask DisposeAsync()
    {
        lock (gate) return new(disposal ??= Task.Run(DisposeOwnedAsync));
    }
    private async Task DisposeOwnedAsync()
    {
        audio.StopSession();
        Exception? retirementFailure = null;
        try { await audio.DisposeAsync(); }
        catch (Exception error) { retirementFailure = error; }
        try { await detach(); }
        catch (Exception error)
        {
            telemetry?.ResourceRetirementFailed(2, audio.TelemetryGeneration,
                (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000_000 /
                    System.Diagnostics.Stopwatch.Frequency));
            if (retirementFailure is not null)
                throw new AggregateException("Audio-only retirement and detach failed.", retirementFailure, error);
            throw;
        }
        if (retirementFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(retirementFailure).Throw();
    }
}
