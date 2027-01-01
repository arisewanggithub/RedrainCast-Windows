using System.Globalization;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Tests;

public sealed class PlaybackStatisticsDisplayTests
{
    [Theory]
    [InlineData(0, "1.00×")]
    [InlineData(1, "1.0001× · Catching up")]
    [InlineData(25, "1.0025× · Catching up")]
    [InlineData(49, "1.0049× · Catching up")]
    [InlineData(50, "1.01× · Catching up")]
    [InlineData(149, "1.01× · Catching up")]
    [InlineData(150, "1.02× · Catching up")]
    [InlineData(300, "1.03× · Catching up")]
    [InlineData(650, "1.07× · Catching up")]
    [InlineData(800, "1.08× · Catching up")]
    [InlineData(1000, "1.10× · Catching up")]
    public void Q5SpeedIsCommandedAndAppendedWithoutReplacingExistingFields(int rate, string expected)
    {
        var playback = Playback();
        var request = new CastRequest("h264", "raw", 60, "auto");
        playback = playback with { Audio = playback.Audio! with { RequestedQ5ExtraRate = rate } };
        foreach (var compact in new[] { false, true })
        {
            var display = PlaybackStatisticsDisplay.Create(request, playback, Receive(), Rates(), 100, 100, null, compact);
            Assert.Equal(expected, Cell(display, "requestedQ5Speed").Value);
            Assert.Equal("requestedQ5Speed", display.Groups[1].Cells[^1].Field.Id);
            Assert.Equal("peakObservedSkew", display.Groups[1].Cells[^2].Field.Id);
        }
        Assert.Contains("Requested Q5 speed: " + expected,
            PlaybackStatisticsText.Format(request, playback, Receive(), Rates(), 100, 100, 100, 100));
        Assert.Contains("Requested Q5 speed: " + expected,
            PlaybackStatisticsText.FormatCompact(request, playback, Receive(), Rates(), 100, 100, 100, 100));
    }

    [Theory]
    [InlineData(0, "1,00×")]
    [InlineData(1, "1,0001× · Rattrapage")]
    [InlineData(50, "1,01× · Rattrapage")]
    [InlineData(800, "1,08× · Rattrapage")]
    public void Q5MultiplierUsesCultureAndLocalizedTemplateAndClearsWithMissingAudio(int rate, string expected)
    {
        string Localize(string key) => key switch
        {
            "StatisticsQ5CatchingUp" => "{0} · Rattrapage",
            "NotAvailable" => "Indisponible",
            _ => RedrainCast.Core.EnglishCatalog.Get(key)
        };
        var playback = Playback();
        var request = new CastRequest("h264", "raw", 60, "auto");
        foreach (var compact in new[] { false, true })
        {
            StatisticsDisplay Display(AudioStatistics? audio) => PlaybackStatisticsDisplay.Create(request,
                playback with { Audio = audio }, Receive(), Rates(), 100, 100, null, compact,
                Localize, CultureInfo.GetCultureInfo("fr-FR"));
            Assert.Equal(expected, Cell(Display(playback.Audio! with { RequestedQ5ExtraRate = rate }), "requestedQ5Speed").Value);
            Assert.Equal("Indisponible", Cell(Display(null), "requestedQ5Speed").Value);
            Assert.Equal(expected, Cell(Display(playback.Audio! with { RequestedQ5ExtraRate = rate }), "requestedQ5Speed").Value);
        }
        Assert.Contains("Requested Q5 speed: N/A", PlaybackStatisticsText.Format(request,
            playback with { Audio = null }, Receive(), Rates(), 100, 100, 100, 100));
    }
    [Theory]
    [InlineData(VideoClockStatus.Independent, "Independent")]
    [InlineData(VideoClockStatus.FollowingAudio, "Following audio")]
    [InlineData(VideoClockStatus.WaitingForAudio, "Waiting for audio")]
    [InlineData(VideoClockStatus.AudioTimingUnavailable, "Timing unavailable")]
    [InlineData(VideoClockStatus.AudioLost, "Audio lost")]
    public void VideoClockReportsActualAdmissionBasis(VideoClockStatus status, string expected)
    {
        var display = PlaybackStatisticsDisplay.Create(new("h264", "raw", 60, "auto"),
            Playback() with { VideoClock = status }, Receive(), Rates(), 100, 100, null);
        Assert.Equal(expected, Cell(display, "videoClock").Value);
    }

    private static PlaybackStatistics Playback() => new(1, 2, 100, 90, 80, 10, 888, 1920, 270, false,
        new(4800, 2400, 480, 9600, 480, 960), new(2, 1_000_000, 900_000, 48000, 100_000, 1), 999_999);
    private static ReceiveStatistics Receive() => new(3, new(100, 1000, 125), new(10, 100, 250),
        new(2, 300, 50_000), new(1, 50, 0), 78, 266, null,
        VideoWaitingQueue: new(1, 200, 0, 3, 3072, 100_000, 512, 250_000, 65536),
        AudioWaitingQueue: new(0, 0, 0, 0, 0, 0, 512, 500_000, null));
    private static PlaybackRates Rates() => new(11.8, 11.8, 8.9, 1.2, 1.4, 25, 3, 5);
    private static StatisticsDisplay Display(bool compact = false) => PlaybackStatisticsDisplay.Create(
        new("h264", "raw", 60, "auto", ConfiguredVideoBitrate: 8_000_000), Playback(), Receive(), Rates(), 3840, 2160, 234.4, compact);
    private static StatisticsCell Cell(StatisticsDisplay display, string id) =>
        display.Groups.SelectMany(g => g.Cells).Concat(display.Kpis).Concat(display.Totals).Concat(display.Footer).Single(c => c.Field.Id == id);

    [Theory]
    [InlineData(true, false, "HDR10 · PQ", "Main 10 · 10-bit", "SDR (tone-mapped)")]
    [InlineData(true, true, "HDR10 · PQ", "Main 10 · 10-bit", "HDR output")]
    [InlineData(false, true, "SDR · BT.709", "Main · 8-bit", "SDR output")]
    [InlineData(false, false, "SDR · BT.709", "Main · 8-bit", "SDR output")]
    public void IncomingRangeDecodedFormatAndActualOutputRemainIndependent(bool hdr, bool nativeHdr,
        string range, string profile, string output)
    {
        var format = new HdrVideoFormat(hdr);
        var p = Playback() with
        {
            Video = new(format, hdr ? VideoTransfer.Pq : VideoTransfer.Bt709, hdr ? "Main 10" : "Main", hdr ? 10 : 8),
            Presentation = VideoPresentationStatistics.ForStream(format, nativeHdr)
        };
        foreach (var compact in new[] { false, true })
        {
            var display = PlaybackStatisticsDisplay.Create(new("h265", null, 60, "auto"), p, Receive(), Rates(), 100, 100, null, compact);
            Assert.Equal(range, Cell(display, "videoDynamicRange").Value);
            Assert.Equal(profile, Cell(display, "videoDecodeFormat").Value);
            Assert.Equal(output, Cell(display, "presentationOutput").Value);
            Assert.Equal(hdr ? 10 : 8, p.Video.BitDepth);
        }
    }

    [Fact]
    public void UnknownsDoNotInventNegotiatedProfileDepthTransferOrSuccessfulOutput()
    {
        var request = new CastRequest("h265", null, 60, "auto", VideoColor: new(true));
        var display = PlaybackStatisticsDisplay.Create(request, Playback(), Receive(), Rates(), 100, 100, null);
        Assert.All(PlaybackStatisticsDisplay.VideoPresentationFields, f => Assert.Equal("N/A", Cell(display, f.Id).Value));
        var p = Playback() with { Video = new(new(true), null, null, null) };
        display = PlaybackStatisticsDisplay.Create(request, p, Receive(), Rates(), 100, 100, null);
        Assert.Equal("HDR10", Cell(display, "videoDynamicRange").Value);
        Assert.Equal("N/A · N/A", Cell(display, "videoDecodeFormat").Value);
        Assert.Equal("N/A", Cell(display, "presentationOutput").Value);
        p = p with { Video = new(new(true), VideoTransfer.Hlg, "Main 10", null) };
        display = PlaybackStatisticsDisplay.Create(request, p, Receive(), Rates(), 100, 100, null);
        Assert.Equal("HDR10 · HLG", Cell(display, "videoDynamicRange").Value);
        Assert.Equal("Main 10 · N/A", Cell(display, "videoDecodeFormat").Value);
        p = p with { Video = new(HdrVideoFormat.Sdr, null, null, 8) };
        display = PlaybackStatisticsDisplay.Create(new("h264", null, 60, "auto"), p, Receive(), Rates(), 100, 100, null);
        Assert.Equal("SDR", Cell(display, "videoDynamicRange").Value);
        Assert.Equal("N/A · 8-bit", Cell(display, "videoDecodeFormat").Value);
    }

    [Theory]
    [InlineData("h264", "Constrained Baseline")]
    [InlineData("h265", "Main")]
    [InlineData("av1", "Main")]
    public void LegacySdrConfigurationKeepsActualDecoderProfileAndDepth(string codec, string profile)
    {
        var p = Playback() with { Video = new(HdrVideoFormat.Sdr, null, profile, 8) };
        var display = PlaybackStatisticsDisplay.Create(new(codec, null, 60, "auto"), p, Receive(), Rates(), 100, 100, null);
        Assert.Equal("SDR", Cell(display, "videoDynamicRange").Value);
        Assert.Equal(profile + " · 8-bit", Cell(display, "videoDecodeFormat").Value);
        Assert.Equal("N/A", Cell(display, "presentationOutput").Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UncappedCaptureLimitDoesNotReplaceMeasuredRates(bool compact)
    {
        var request = new CastRequest("h264", null, 0, "auto");
        var display = PlaybackStatisticsDisplay.Create(request, Playback(), Receive(), Rates(), 100, 200, null, compact);
        Assert.Equal("Uncapped", Cell(display, "captureLimit").Value);
        Assert.Equal(11.8, Cell(display, "receivedFps").Number);
        Assert.Equal(8.9, Cell(display, "presentedFps").Number);
        var localized = PlaybackStatisticsDisplay.Create(request, Playback(), Receive(), Rates(), 100, 200, null,
            compact, key => key == "Uncapped" ? "Sans limite" : RedrainCast.Core.EnglishCatalog.Get(key));
        Assert.Equal("Sans limite", Cell(localized, "captureLimit").Value);
    }

    [Fact]
    public void UncappedLimitDoesNotReplaceHdrStreamOrPresentationMetadata()
    {
        var format = new HdrVideoFormat(true);
        var playback = Playback() with
        {
            Video = new(format, VideoTransfer.Pq, "Main 10", 10),
            Presentation = VideoPresentationStatistics.ForStream(format, true)
        };
        var display = PlaybackStatisticsDisplay.Create(
            new("h265", null, 0, "auto", VideoColor: format), playback, Receive(), Rates(), 100, 100, null);
        Assert.Equal("Uncapped", Cell(display, "captureLimit").Value);
        Assert.Equal("HDR10 · PQ", Cell(display, "videoDynamicRange").Value);
        Assert.Equal("Main 10 · 10-bit", Cell(display, "videoDecodeFormat").Value);
        Assert.Equal("HDR output", Cell(display, "presentationOutput").Value);
    }

    [Fact]
    public void GoldenContractHasExactStableIdsLabelsUnitsAndOrder()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures",
            "playback-statistics-display-contract.json")));
        var root = document.RootElement;
        var display = Display();
        void Match(JsonElement fields, IEnumerable<StatisticsCell> actual) =>
            Assert.Equal(fields.EnumerateArray().Select(f => (f.GetProperty("id").GetString(), f.GetProperty("label").GetString(),
                f.TryGetProperty("unit", out var unit) ? unit.GetString() : null)),
                actual.Select(c => ((string?)c.Field.Id, (string?)c.Field.Label, c.Field.Unit)));
        Assert.False(root.GetProperty("wireContractChanged").GetBoolean());
        Assert.Equal(PlaybackStatisticsDisplay.Title, root.GetProperty("title").GetString());
        Match(root.GetProperty("kpis"), display.Kpis);
        var groups = root.GetProperty("groups").EnumerateArray().ToArray();
        for (var i = 0; i < groups.Length; i++)
        {
            Assert.Equal(groups[i].GetProperty("id").GetString(), display.Groups[i].Id);
            Assert.Equal(groups[i].GetProperty("title").GetString(), display.Groups[i].Title);
            Match(groups[i].GetProperty("fields"), display.Groups[i].Cells);
        }
        Assert.Equal(root.GetProperty("videoTotals").EnumerateArray().Select(x => x.GetString()), display.Totals.Select(c => c.Field.Label));
        Assert.Equal(root.GetProperty("footer").EnumerateArray().Select(x => x.GetString()), display.Footer.Select(c => c.Field.Label));
        var connections = root.GetProperty("connections");
        Assert.Equal(PlaybackStatisticsDisplay.ConnectionsTitle, connections.GetProperty("title").GetString());
        Assert.Equal(connections.GetProperty("columns").EnumerateArray().Select(x => x.GetString()), PlaybackStatisticsDisplay.ConnectionColumns);
        Assert.Equal(connections.GetProperty("rows").EnumerateArray().Select(x => x.GetString()), display.Connections.Select(c => c.Channel));
        Assert.Equal(PlaybackStatisticsDisplay.QueueNote, connections.GetProperty("footnote").GetString());
        Assert.Equal(root.GetProperty("notes").EnumerateArray().Select(x => x.GetString()), PlaybackStatisticsDisplay.Notes);
    }

    [Fact]
    public void ValuesDistinguishActualConfiguredTotalsRecentAndSourceClocks()
    {
        var display = Display();
        Assert.Equal("H.264", Cell(display, "videoCodec").Value);
        Assert.Equal("888 × 1920 px", Cell(display, "encodedSize").Value);
        Assert.Equal("3840 × 2160 px", Cell(display, "canvasSize").Value);
        Assert.Equal("≤60 FPS", Cell(display, "captureLimit").Value);
        Assert.Equal("270° · Auto", Cell(display, "rotation").Value);
        Assert.Equal("1.2 Mbps", Cell(display, "videoBitrate").Value);
        Assert.Equal("8.0 Mbps", Cell(display, "configuredVideoBitrate").Value);
        Assert.Equal("PCM", Cell(display, "audioCodec").Value);
        Assert.Equal("10.0 (+3.0) ms", Cell(display, "insertedSilence").Value);
        Assert.Equal("20.0 (+5.0) ms", Cell(display, "discardedPcm").Value);
        Assert.Equal("+100.0 ms", Cell(display, "avSkew").Value);
        Assert.Equal("234.4 ms", Cell(display, "peakObservedSkew").Value);
        Assert.Equal("90", Cell(display, "decodedTotal").Value);
        Assert.Equal(90, Cell(display, "decodedTotal").Counter);
        Assert.Equal("25.0%", Cell(display, "recentSkippedPercent").Value);
        Assert.True(Cell(display, "recentSkippedPercent").Highlight);
        Assert.Equal(new StatisticsConnection("Video", "1 (3) / 512", "0.0 (100.0) / 250.0", "0.2 (3.0) / 64.0",
            "125.0 ms", "—"), display.Connections[0]);
        Assert.Equal(new StatisticsConnection("Audio", "0 (0) / 512", "0.0 (0.0) / 500.0", "0.0 (0.0) / N/A",
            "250.0 ms", "—"), display.Connections[1]);
        Assert.Equal(new StatisticsConnection("Control", "—", "—", "—", "266.0 ms", "78.0 ms"), display.Connections[2]);
    }

    [Theory]
    [InlineData(false, "opus", 0.128, "128,0 kbps", "8,0 Mbps")]
    [InlineData(true, "opus", 0.128, "128 kbps", "8 Mbps")]
    [InlineData(true, "opus", 0.0008, "0,8 kbps", "8 Mbps")]
    [InlineData(false, "opus", 0.0, "0,0 kbps", "8,0 Mbps")]
    [InlineData(true, "opus", 0.0, "0 kbps", "8 Mbps")]
    [InlineData(false, "opus", null, "N/A", "8,0 Mbps")]
    [InlineData(true, null, 0.128, "N/A", "8 Mbps")]
    public void AudioBitrateDisplaysDecimalKilobitsWhileVideoRemainsMegabits(bool compact, string? audioCodec,
        double? audioMbps, string expectedAudio, string expectedConfiguredVideo)
    {
        var request = new CastRequest("h264", audioCodec, 60, "auto", ConfiguredVideoBitrate: 8_000_000);
        var display = PlaybackStatisticsDisplay.Create(request, Playback(), Receive(), Rates() with { AudioMbps = audioMbps },
            100, 100, null, compact, culture: CultureInfo.GetCultureInfo("fr-FR"));
        Assert.Equal(expectedAudio, Cell(display, "audioBitrate").Value);
        Assert.Equal("1,2 Mbps", Cell(display, "videoBitrate").Value);
        Assert.Equal(expectedConfiguredVideo, Cell(display, "configuredVideoBitrate").Value);
    }

    [Theory]
    [InlineData(102L, "<0,1 (3,0) / 64,0")]
    [InlineData(103L, "0,1 (3,0) / 64,0")]
    [InlineData(2048L, "2,0 (3,0) / 64,0")]
    public void QueuedSizeUsesLocalizedKibibytesWithOneDecimalInCompactMode(long bytes, string expected)
    {
        var r = Receive() with { VideoWaitingQueue = new(1, bytes, 0, 3, 3072, 100_000, 512, 250_000, 65536) };
        var display = PlaybackStatisticsDisplay.Create(new("h264", "raw", 60, "auto"), Playback(), r, Rates(),
            100, 100, null, compact: true, culture: CultureInfo.GetCultureInfo("fr-FR"));
        Assert.Equal(expected, display.Connections[0].Size);
        Assert.Equal("0,0 (100,0) / 250,0", display.Connections[0].Span);
    }

    [Fact]
    public void MissingWaitingSnapshotIsUnknownNeverInclusiveQueueFallback()
    {
        var r = Receive() with { VideoWaitingQueue = null };
        var display = PlaybackStatisticsDisplay.Create(new("h265", null, 240, "auto"), Playback() with { Audio = null, Sync = null },
            r, new(0, 0, 0, null, null, 0, null, null), 0, 0, null);
        Assert.All(display.Connections.Take(2), row =>
            Assert.Equal(("N/A", "N/A", "N/A"), (row.Packets, row.Span, row.Size)));
        Assert.Equal("H.265 (HEVC)", Cell(display, "videoCodec").Value);
        Assert.Equal("Off", Cell(display, "audioCodec").Value);
        foreach (var id in new[] { "canvasSize", "audioBitrate", "pcmBufferTarget", "devicePadding", "insertedSilence",
                     "discardedPcm", "avSkew", "peakObservedSkew", "networkLoss" })
            Assert.Equal("N/A", Cell(display, id).Value);
        Assert.False(Cell(display, "recentSkippedPercent").Highlight);
        Assert.All(display.Kpis.Take(3), c => Assert.Equal(0, c.Number));
    }

    [Fact]
    public void ObservedPeakUsesOnlyOverlaySamplesAndResetsWithoutChangingDiagnosticPeak()
    {
        var peak = new StatisticsObservedPeak();
        var p = Playback();
        Assert.Equal(100, peak.Sample(p, Receive(), true));
        Assert.Equal(100, peak.Sample(p with { Sync = p.Sync! with { SignedSkewUs = -50_000 } }, Receive(), false));
        Assert.Equal(200, peak.Sample(p with { Sync = p.Sync! with { SignedSkewUs = -200_000 } }, Receive(), false));
        Assert.Equal(100, peak.Sample(p with { Epoch = 2 }, Receive(), false));
        Assert.Equal(100, peak.Sample(p with { Generation = 3, Sync = p.Sync! with { Generation = 3 } }, Receive(), false));
        Assert.Equal(100, peak.Sample(p, Receive() with { Session = 4 }, false));
        Assert.Null(peak.Sample(p with { Sync = null }, Receive(), true));
        peak.Reset();
        Assert.Null(peak.Sample(p with { Sync = null }, Receive(), false));
        Assert.Equal(999_999, p.PeakAbsoluteSkewUs);
    }

    [Fact]
    public void StaleGenerationTimingIsNotAValidSkewOrPeakSample()
    {
        var p = Playback() with { Sync = Playback().Sync! with { Generation = 1 } };
        var peak = new StatisticsObservedPeak();
        Assert.Null(peak.Sample(p, Receive(), true));
        var display = PlaybackStatisticsDisplay.Create(new("h264", "raw", 60, "auto"), p, Receive(), Rates(), 100, 100, null);
        Assert.Equal("N/A", Cell(display, "avSkew").Value);
    }

    [Theory]
    [InlineData("av1", "AV1", "opus", "Opus")]
    [InlineData("h265", "H.265 (HEVC)", "opus", "Opus")]
    [InlineData("h264", "H.264", "raw", "PCM")]
    public void CodecNamesFollowSharedContract(string codec, string label, string audio, string audioLabel)
    {
        var display = PlaybackStatisticsDisplay.Create(new(codec, audio, 120, "auto"), Playback(), Receive(), Rates(), 100, 200, null);
        Assert.Equal(label, Cell(display, "videoCodec").Value);
        Assert.Equal(audioLabel, Cell(display, "audioCodec").Value);
    }

    [Fact]
    public void NumericFormattingIsInvariantFiniteAndCompactWithoutChangingSampleMath()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.Equal("11.8", PlaybackStatisticsDisplay.Number(11.8));
            Assert.Equal("N/A", PlaybackStatisticsDisplay.Number(double.NaN));
            Assert.Equal("N/A", PlaybackStatisticsDisplay.Number(double.PositiveInfinity));
            Assert.Equal("1.2E6", PlaybackStatisticsDisplay.Number(1_234_567, true));
            Assert.Equal(Rates().ReceivedFps, Display(true).Kpis[0].Number);
            Assert.Equal(Display().Groups.SelectMany(g => g.Cells).Select(c => c.Field),
                Display(true).Groups.SelectMany(g => g.Cells).Select(c => c.Field));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }
}
