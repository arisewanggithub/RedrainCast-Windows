using RedrainCast.Send.Core;

namespace RedrainCast.App;

public sealed partial class MainWindow
{
    private readonly LiveTelemetryRegistry liveTelemetry = new();
    private LiveTelemetryListener? liveTelemetryListener;
    private bool liveTelemetryDiagnosticsConsent;
    private event Action? liveTelemetryEndpointChanged;

    private string LiveTelemetryEndpoint() =>
        liveTelemetryListener is { IsRunning: true } listener
            ? strings.LeftToRight(listener.Endpoint.ToString()) : L("RemoteLiveInactive");

    private async Task ReconcileLiveTelemetryAsync()
    {
        if (liveTelemetryListener is { IsRunning: true } && settings.AllowRemoteLiveTelemetry &&
            liveTelemetryDiagnosticsConsent == settings.AllowRemoteLiveDiagnostics) return;
        await StopLiveTelemetryAsync();
        if (!settings.AllowRemoteLiveTelemetry || closing || isolated) return;
        try
        {
            var address = LiveTelemetryListener.EligibleAddresses().FirstOrDefault();
            if (address is null) throw new InvalidOperationException("No eligible private IPv4 interface is available.");
            var consentSettings = settings;
            var listener = LiveTelemetryListener.Start(liveTelemetry, address, consent: true,
                report: value => Diagnostic($"Remote live telemetry: {value}."),
                diagnosticConsentSettings: consentSettings);
            liveTelemetryListener = listener;
            liveTelemetryDiagnosticsConsent = consentSettings.AllowRemoteLiveDiagnostics;
            WatchLiveTelemetryListener(listener);
            NotifyLiveTelemetryEndpointChanged();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or
            System.Net.NetworkInformation.NetworkInformationException or System.Net.Sockets.SocketException or
            UnauthorizedAccessException or System.Security.SecurityException or PlatformNotSupportedException)
        {
            Diagnostic("Remote live telemetry listener unavailable.");
        }
    }

    private async Task StopLiveTelemetryAsync()
    {
        var listener = liveTelemetryListener;
        liveTelemetryListener = null;
        liveTelemetryDiagnosticsConsent = false;
        NotifyLiveTelemetryEndpointChanged();
        if (listener is null) return;
        listener.Stop();
        try { await listener.DisposeAsync(); }
        catch (Exception) { Diagnostic("Remote live telemetry listener shutdown failed."); }
    }

    private void WatchLiveTelemetryListener(LiveTelemetryListener listener) =>
        _ = listener.Completion.ContinueWith(task =>
        {
            _ = task.Exception;
            NotifyLiveTelemetryEndpointChanged();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    private void NotifyLiveTelemetryEndpointChanged() =>
        _ = DispatcherQueue.TryEnqueue(() => liveTelemetryEndpointChanged?.Invoke());
}
