using System.Globalization;
using System.Text.Json;
using RedrainCast.Send.Core;

namespace RedrainCast.Send.Media;

public sealed class WorkerVideoSource : ProcessVideoSource, IHdrVideoSource, IWindowsSenderTimingSource
{
    public override bool SupportsStreamRecovery => true;
    private readonly CaptureSource source;
    private CaptureSettings settings;
    private bool hdrConfigured;
    private readonly Action<string> diagnostic;
    public override RedrainCast.Protocol.HdrVideoFormat ColorFormat => settings.VideoColor ?? RedrainCast.Protocol.HdrVideoFormat.Sdr;
    public bool NativeHdrEligible { get; }
    public void EnableWindowsEstimatedTiming()
    {
        EnsureNotPrepared();
        EncoderCompatibility.ValidateWindowsTimingCapture(settings.VideoCodec,
            ColorFormat.Hdr10, source.ReadColor(diagnostic).Hdr);
        settings = settings with { SyncVideoToAudio = true };
    }
    public ValueTask ConfigureHdrAsync(bool enabled, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EnsureNotPrepared();
        if (hdrConfigured) throw new InvalidOperationException("HDR configuration cannot be changed. Restart sharing.");
        var format = HdrCaptureFormat.Configure(source, settings, enabled, diagnostic);
        settings = settings with { VideoColor = format.Hdr10 ? format : null };
        settings.Validate();
        hdrConfigured = true;
        return ValueTask.CompletedTask;
    }
    protected override string Kind => "Capture worker";
    protected override bool ForwardDiagnostics => true;
    protected override bool RequiresStartCommand => true;
    protected override bool UsePreparedDimensions => settings.MaxSize == CaptureSettings.OriginalSize;
    protected override CancellationToken SourceClosed => source.Closed;
    protected override void ValidateSource()
    {
        source.EnsureAvailable();
        var selectedTiming = settings.SyncVideoToAudio && settings.EnableVideo && settings.EnableAudio;
        if (ColorFormat.Hdr10 || selectedTiming)
        {
            var color = source.ReadColor(diagnostic);
            HdrCaptureFormat.ValidateActive(source, ColorFormat, color, selectedTiming);
            if (selectedTiming)
                EncoderCompatibility.ValidateWindowsTimingCapture(settings.VideoCodec, ColorFormat.Hdr10, color.Hdr);
        }
    }

    public WorkerVideoSource(string executable, CaptureSource source, CaptureSettings settings, Action<string> diagnostic)
        : this(executable, source, settings, diagnostic, ReadOutputSize(source, settings))
    {
    }

    private WorkerVideoSource(string executable, CaptureSource source, CaptureSettings settings, Action<string> diagnostic,
        (int Width, int Height) outputSize)
        : base(ExecutablePath(executable), outputSize.Width, outputSize.Height, settings.VideoCodec,
            $"Isolated hardware {settings.VideoCodec}", diagnostic, 1024L * 1024 * 1024)
    {
        settings.Validate();
        source.EnsureAvailable();
        var color = source.ReadColor(diagnostic);
        if (settings.SyncVideoToAudio && settings.EnableVideo && settings.EnableAudio)
            EncoderCompatibility.ValidateWindowsTimingCapture(settings.VideoCodec, settings.VideoColor?.Hdr10 == true, color.Hdr);
        EncoderCompatibility.ValidateCapture(0, color.Hdr, settings.VideoCodec);
        NativeHdrEligible = HdrCaptureFormat.Eligible(source, settings, color, diagnostic);
        this.source = source;
        this.settings = settings;
        this.diagnostic = diagnostic;
    }

    private static string ExecutablePath(string appExecutable) => Path.GetFullPath(appExecutable);

    private static (int Width, int Height) ReadOutputSize(CaptureSource source, CaptureSettings settings)
    {
        var size = source.Item.Size;
        return settings.OutputSize(size.Width, size.Height);
    }

    protected override IEnumerable<string> Arguments() =>
    [
        "--capture-worker", CaptureWorkerHandshake.PreparationArgument, source.Handle.ToInt64().ToString(CultureInfo.InvariantCulture),
        source.IsWindow ? "window" : "display", JsonSerializer.Serialize(settings, CaptureSettingsJsonContext.Default.CaptureSettings),
        Width.ToString(CultureInfo.InvariantCulture), Height.ToString(CultureInfo.InvariantCulture),
        source.WindowProcessId.ToString(CultureInfo.InvariantCulture), source.WindowThreadId.ToString(CultureInfo.InvariantCulture)
    ];
}
