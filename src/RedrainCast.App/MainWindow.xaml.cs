using System.Globalization;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using RedrainCast.Core;
using RedrainCast.Receive.Core;
using RedrainCast.Send.Core;
using RedrainCast.Send.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Capture;
using ReceiverDiscovery = RedrainCast.Send.Core.ReceiverDiscovery;
using LocalDiscovery = RedrainCast.Receive.Core.Discovery;

namespace RedrainCast.App;

public sealed partial class MainWindow : Window
{
    private sealed record AddressRow(string Adapter, string DisplayAddress, string CanonicalAddress);

    private readonly SessionRoles roles = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly VideoHost video;
    private readonly WindowLayoutController layout;
    private readonly DispatcherTimer statisticsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly PlaybackRateSampler statisticsRates = new();
    private readonly bool isolated;
    private readonly List<string> diagnostics = [];
    private DiagnosticLog? diagnosticLog;
    private string? diagnosticLogPath;
    private string? diagnosticLogError;
    private readonly HashSet<IPAddress> localAddresses = [IPAddress.Loopback, IPAddress.IPv6Loopback];
    private ReceiverUiState receiverState = new();
    private ReceiverServer? receiver;
    private bool stoppingIncomingAudio;
    private Task? startup;
    private Task discovery = Task.CompletedTask;
    private Task? sending;
    private CancellationTokenSource? sendStop;
    private readonly SenderLiveAuthority? liveAuthority;
    private (SenderLiveAuthority Authority, SenderLiveAuthority.CastToken CastToken)? activeLiveCast;
    private OutgoingCast? outgoing;
    private IReadOnlyList<ReceiverEndpoint> discovered = [];
    private IReadOnlyList<ReceiverGroup> discoveredGroups = [];
    private readonly ReceiverDirectory nearbyDirectory;
    private readonly ObservableCollection<ReceiverRow> receiverCards = [];
    private ComboBox? nearbyAddressPopup;
    private CaptureSource? source;
    private CancellationTokenRegistration sourceClosedNotice;
    private CaptureSettings settings = new();
    private TelemetryReportWorker? telemetryReports;
    private ContentDialog? currentDialog;
    private readonly AppStrings strings = AppStrings.Current;
    private SystemLanguageNotifications? languageNotifications;
    private XamlRoot? observedRoot;
    private Func<string>? problemTitle;
    private Func<string>? problemMessage;
    private string? copiedEndpoint;
    private string L(string key, params object?[] values) => strings.Get(key, values);
    private TextBlock InputHeader(string key) => new()
    {
        Text = L(key), FlowDirection = strings.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
        TextWrapping = TextWrapping.Wrap
    };
    private int receiverGeneration;
    private bool closing;
    private bool picking;
    private TaskCompletionSource? pickerFinished;
    private CancellationTokenSource? pickerCancellation;
    private bool receiverFaulted;
    private bool discoveryFailed;
    private bool showingVideo;
    private AppWindowPresenter? presenterBeforePlayback;
    private readonly string instanceId = Guid.NewGuid().ToString("N");
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RedrainCast", "settings.json");
    private static string DiagnosticDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RedrainCast", "Logs");

    public MainWindow(bool isolated = false, Func<IReadOnlyList<string>>? preferredLanguages = null,
        SenderLiveAuthority? liveAuthority = null)
    {
        this.isolated = isolated;
        this.liveAuthority = liveAuthority;
        nearbyDirectory = new ReceiverDirectory(instanceId);
        InitializeComponent();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "RedrainCast.ico");
        if (!File.Exists(iconPath))
            throw new FileNotFoundException("The required RedrainCast window icon is missing.", iconPath);
        AppWindow.SetIcon(iconPath);
        Title = "RedrainCast";
        DeviceName.Text = Environment.MachineName;
        VersionText.Text = L("Version", AppVersion.Current().Label);
        if (!isolated)
        {
            telemetryReports = new(TelemetryFailureReportStore.ForCurrentUser(), error =>
            {
                var failure = new IOException("Automatic telemetry report could not be saved.", error);
                if (!DispatcherQueue.TryEnqueue(() => Report(failure)))
                    System.Diagnostics.Trace.TraceError("Telemetry storage failure could not be shown: {0}", failure);
            });
            try
            {
                diagnosticLog = new DiagnosticLog(DiagnosticDirectory);
                diagnosticLogPath = diagnosticLog.FilePath;
                Diagnostic($"App started: version={AppVersion.Current().Label}, pid={Environment.ProcessId}, " +
                    $"architecture={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, OS={Environment.OSVersion}; log={diagnosticLogPath}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                diagnosticLogError = error.Message;
                Report(new IOException($"Diagnostic logging could not start in {DiagnosticDirectory}. {error.Message}", error));
            }
        }
        video = new(VideoSurface, detail => OnReceiverNotice(new("Video", detail), receiverGeneration));
        try { video.SetDisplayWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)); }
        catch (Exception error) { Report(error); }
        AppWindow.Changed += DisplayChanged;
        statisticsTimer.Tick += StatisticsTick;
        video.StatisticsAvailabilityChanged += UpdateStatisticsVisibility;
        WindowRoot.Loaded += ObserveRoot;
        layout = new(this, HomePage, Report);
        strings.Changed += RefreshLanguage;
        strings.Start(DispatcherQueue, error => Diagnostic($"Localization: {error}"), preferredLanguages);
        try { languageNotifications = new(this, strings.Reconcile); }
        catch (Exception error) { Report(error); }
        WindowRoot.ActualThemeChanged += (_, _) => UpdateTitleBar();
        UpdateTitleBar();
        AppWindow.Closing += OnClosing;
        Closed += (_, _) =>
        {
            statisticsTimer.Stop();
            statisticsTimer.Tick -= StatisticsTick;
            video.StatisticsAvailabilityChanged -= UpdateStatisticsVisibility;
            AppWindow.Changed -= DisplayChanged;
            ClearStatistics();
            video.Dispose();
            layout.Dispose();
            WindowRoot.Loaded -= ObserveRoot;
            if (observedRoot is not null) observedRoot.Changed -= RootPresentationChanged;
            languageNotifications?.Dispose();
            strings.Changed -= RefreshLanguage;
            strings.Stop();
            sourceClosedNotice.Dispose();
            source?.Dispose();
            var log = diagnosticLog;
            diagnosticLog = null;
            try { log?.Dispose(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                diagnosticLogError = error.Message;
                Report(new IOException($"Diagnostic log could not close. {error.Message}", error));
            }
            lifetime.Dispose();
        };
    }

    internal Task InitializeAsync() => startup ??= InitializeCoreAsync();

    private void DisplayChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (closing) return;
        try { video.RefreshDisplay(); }
        catch (Exception error) { Report(error); }
    }

    private void ObserveRoot(object sender, RoutedEventArgs args)
    {
        if (observedRoot is not null) observedRoot.Changed -= RootPresentationChanged;
        observedRoot = WindowRoot.XamlRoot;
        observedRoot.Changed += RootPresentationChanged;
        strings.Reconcile();
    }

    private void RootPresentationChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        UpdateStatisticsVisibility();
        if (sender.IsHostVisible) strings.Reconcile();
    }

    private async Task InitializeCoreAsync()
    {
        if (!isolated)
        {
            LoadSettings();
            await ReconcileLiveTelemetryAsync();
            if (settings.EnableVideo)
            {
                try { SetSource(WindowsVideoSource.SelectDefaultDisplay()); }
                catch (Exception error) { ReportAction(error, "ChooseSourceFirst"); }
            }
        }
        await StartReceiverAsync();
        if (!isolated) discovery = DiscoverAsync();
    }

    private void Diagnostic(string detail)
    {
        void Apply()
        {
            var line = $"{DateTimeOffset.Now:O} {detail}";
            diagnostics.Add(line);
            while (diagnostics.Count > 100) diagnostics.RemoveAt(0);
            try { diagnosticLog?.Write(line); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                var failed = diagnosticLog;
                diagnosticLog = null;
                try { failed?.Dispose(); }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    error = new AggregateException("Diagnostic write and cleanup failed.", error, cleanupError);
                }
                diagnosticLogError = error.Message;
                Report(new IOException($"Diagnostic logging stopped. {error.Message}", error));
            }
        }
        if (DispatcherQueue.HasThreadAccess) Apply();
        else DispatcherQueue.TryEnqueue(Apply);
    }

    private void Report(Exception error) => ReportAction(error, "RetryAction");

    private void ReportAction(Exception error, string messageKey, params object?[] values)
    {
        Diagnostic(error.ToString());
        problemTitle = () => L("ActionFailed");
        var key = error is UiActionException action ? action.Key : messageKey;
        problemMessage = () => L(key, values) + "\n" + L("TechnicalDetails", strings.LeftToRight(error.Message));
        RefreshProblem();
        Problem.Severity = InfoBarSeverity.Error;
        Problem.IsOpen = true;
    }

    private void RefreshProblem()
    {
        if (problemTitle is not null) Problem.Title = problemTitle();
        if (problemMessage is not null) Problem.Message = problemMessage();
    }

    private void RefreshSourceLabel()
    {
        ShareSourceTitle.Text = L(!settings.EnableVideo ? "AudioOnly" : settings.EnableAudio ? "VideoAndAudio" : "ShareSource");
        SourceLabel.Text = !settings.EnableVideo ? L("AudioSourceOutput") : source is null ? L("ChooseSource") :
            source.Closed.IsCancellationRequested ? L("SourceClosed") :
            L("SourceDimensions", strings.LeftToRight(source.Item.DisplayName),
                strings.LeftToRight(source.Item.Size.Width.ToString(CultureInfo.InvariantCulture)),
                strings.LeftToRight(source.Item.Size.Height.ToString(CultureInfo.InvariantCulture)));
    }

    private void RefreshLanguage()
    {
        HomePage.FlowDirection = strings.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        PlaybackStatsPanel.FlowDirection = HomePage.FlowDirection;
        if (currentDialog is not null) currentDialog.FlowDirection = HomePage.FlowDirection;
        VersionText.Text = L("Version", AppVersion.Current().Label);
        RefreshSourceLabel();
        if (copiedEndpoint is not null) AddressFeedback.Text = L("CopiedAddress", strings.LeftToRight(copiedEndpoint));
        RefreshProblem();
        RefreshStatisticsLanguage();
        Render();
    }

    private void OnReceiverNotice(ReceiverNotice notice, int generation)
    {
        void Apply()
        {
            if (closing || generation != receiverGeneration) return;
            Diagnostic($"{notice.State}: {notice.Detail}");
            receiverState = receiverState.Apply(notice);
            if (notice.State == "Listening" && notice.Detail.StartsWith("Cast resources released", StringComparison.Ordinal))
                receiverState = receiverState with { Connecting = false, ProblemCode = receiverFaulted ? receiverState.ProblemCode : null };
            if (notice.ListeningEndpoints is not null)
            {
                AddressFeedback.Text = "";
                copiedEndpoint = null;
                localAddresses.Clear();
                localAddresses.UnionWith([IPAddress.Loopback, IPAddress.IPv6Loopback]);
                if (notice.SelfAddresses is not null) localAddresses.UnionWith(notice.SelfAddresses);
                else foreach (var endpoint in notice.ListeningEndpoints) localAddresses.Add(EndpointText.Parse(endpoint).Address);
            }
            if (notice.State is "Start failed" or "Listener failed" or "Cleanup failed") receiverFaulted = true;
            if (receiverState.ProblemCode is not null && notice.State == receiverState.ProblemCode)
            {
                var problemState = receiverState;
                problemTitle = () => L(ReceiverPresentation.TitleKey(problemState));
                problemMessage = () => L(ReceiverPresentation.ProblemKey(problemState)) + "\n" + L("TechnicalDetails", strings.LeftToRight(notice.Detail));
                RefreshProblem();
                Problem.Severity = receiverState.IsWarning ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
                Problem.IsOpen = true;
            }
            Render();
        }
        if (DispatcherQueue.HasThreadAccess) Apply();
        else DispatcherQueue.TryEnqueue(Apply);
    }

    private IDisposable? AcquireReceiving()
    {
        var lease = roles.TryAcquire(CastRole.Receiving);
        if (lease is not null) DispatcherQueue.TryEnqueue(Render);
        return lease;
    }

    private Task StartReceiverAsync(int port = 0, IPAddress? bindAddress = null)
    {
        if (closing || receiver is not null) return Task.CompletedTask;
        receiverState = new();
        AddressFeedback.Text = "";
        copiedEndpoint = null;
        receiverFaulted = false;
        var generation = ++receiverGeneration;
        ReceiverServer? candidate = null;
        var address = bindAddress ?? (isolated ? IPAddress.Loopback : IPAddress.Any);
        try
        {
            candidate = new(Environment.MachineName, video, notice => OnReceiverNotice(notice, generation),
                port, bindAddress ?? (isolated ? IPAddress.Loopback : null), AcquireReceiving, instanceId,
                preferDefaultPort: !isolated, clockTestDiagnostics: receiverClockTestDiagnostics);
            candidate.Start(advertise: !isolated);
            receiver = candidate;
            if (isolated)
                OnReceiverNotice(new("Listening", IPAddress.IsLoopback(address) ? "Isolated loopback listener." : "Owned LAN test listener.",
                    [LocalDiscovery.DisplayEndpoint(address, candidate.Port)]), generation);
        }
        catch (Exception error) when (error is SocketException or ArgumentException or NetworkInformationException)
        {
            return HandleStartFailureAsync(candidate, error, port);
        }
        Render();
        return Task.CompletedTask;
    }

    private async Task HandleStartFailureAsync(ReceiverServer? candidate, Exception error, int port)
    {
        var generation = ++receiverGeneration;
        try
        {
            if (candidate is not null) await candidate.DisposeAsync();
        }
        catch (Exception cleanupError)
        {
            OnReceiverNotice(new("Cleanup failed", $"Listener startup failed: {error.Message}. Cleanup also failed: {cleanupError}"), generation);
            return;
        }
        var guidance = port == 0 ? "Windows could not allocate a TCP listener. Check network permissions, then reopen RedrainCast." :
            $"Close other receivers using TCP {port}, then reopen RedrainCast.";
        OnReceiverNotice(new("Start failed", $"{error.Message} {guidance} Sending remains available."), generation);
    }

    private async Task StopReceiverAsync()
    {
        ++receiverGeneration;
        var previous = receiver;
        receiver = null;
        if (previous is not null) await previous.DisposeAsync();
        receiverState = new() { Stopped = true };
        Render();
    }

    private async Task DiscoverAsync()
    {
        try
        {
            await new ReceiverDiscovery(nearbyDirectory).RunDirectoryAsync(items => DispatcherQueue.TryEnqueue(() =>
            {
                discoveredGroups = items;
                discovered = items.SelectMany(group => group.Endpoints.Select(candidate => candidate.Endpoint)).ToArray();
                RenderDevices();
            }), detail => DispatcherQueue.TryEnqueue(() =>
            {
                Diagnostic(detail);
                problemTitle = () => L("InvalidAdvertisement");
                problemMessage = () => L("TechnicalDetails", strings.LeftToRight(detail));
                RefreshProblem();
                Problem.Severity = InfoBarSeverity.Warning;
                Problem.IsOpen = true;
            }), lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            discoveryFailed = true;
            DispatcherQueue.TryEnqueue(() =>
            {
                ReportAction(error, "DiscoveryUnavailable");
                RenderDevices();
            });
        }
    }

    private bool IsSelf(ReceiverEndpoint endpoint) =>
        endpoint.InstanceId == instanceId ||
        receiver is not null && ManualDestinationCheck.IsLocalAddress(endpoint.Address, localAddresses) &&
        endpoint.Port == receiver.Port;

    private bool CanSend => !closing && !picking && receiverState.ProblemCode != "Cleanup failed" &&
        roles.Role == CastRole.Idle && (settings.EnableVideo || settings.EnableAudio);

    private bool HasCaptureSource => source is not null && !source.Closed.IsCancellationRequested;

    private void RenderDevices()
    {
        var nearby = discovered.Where(endpoint => !IsSelf(endpoint)).ToArray();
        var groups = discoveredGroups.Select(group => group with
        {
            Endpoints = group.Endpoints.Where(candidate => !IsSelf(candidate.Endpoint)).ToArray()
        }).Where(group => group.Endpoints.Count != 0).ToArray();
        var presented = outgoing is null ? null : outgoing with
        {
            Parameters = !settings.EnableVideo ? L("AudioOnly") : settings.EnableAudio
                ? L("VideoAndAudio") + " - " + outgoing.Parameters : outgoing.Parameters,
            Notice = outgoing.NoticeKey is not null ? L(outgoing.NoticeKey) : string.IsNullOrEmpty(outgoing.Notice) ? "" :
                L("OperationalNotice") + "\n" + L("TechnicalDetails", strings.LeftToRight(outgoing.Notice))
        };
        var rows = isolated && discoveredGroups.Count == 0
            ? ReceiverRows.Create(nearby, presented, CanSend, key => L(key), (action, name) => L("ActionHelp", action, name))
            : ReceiverRows.CreateGroups(groups, presented, CanSend, key => L(key), (action, name) => L("ActionHelp", action, name));
        // Isolated self-tests inspect the legacy row array.
        if (isolated) ReceiverList.ItemsSource = rows;
        else
        {
            ReceiverList.ItemsSource ??= receiverCards;
            if (nearbyAddressPopup is null || !ReceiverCardReconciliation.IsCurrent(receiverCards, rows))
            {
                if (nearbyAddressPopup is { } popup)
                {
                    nearbyAddressPopup = null;
                    popup.IsDropDownOpen = false;
                }
                ReceiverCardReconciliation.Update(receiverCards, rows);
            }
        }
        var nearbyCount = isolated && discoveredGroups.Count == 0 ? nearby.Length : groups.Length;
        DiscoveryStatus.Text = discoveryFailed
            ? L(outgoing is null ? "DiscoveryUnavailable" : "DiscoveryUnavailableActive")
            : nearbyCount == 0
                ? L(outgoing is null ? "NoReceivers" : "NoReceiversActive")
                : L("ReceiverCount", nearbyCount);
    }

    public static Visibility OptionalTextVisibility(string text) => string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility CardVisibility(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void NearbyAddress_DropDownOpened(object sender, object args) => nearbyAddressPopup = (ComboBox)sender;

    private void NearbyAddress_DropDownClosed(object sender, object args)
    {
        if (!ReferenceEquals(nearbyAddressPopup, sender)) return;
        nearbyAddressPopup = null;
        RenderDevices();
    }

    private void Render()
    {
        var role = roles.Role;
        var paused = role == CastRole.Sending;
        ReadinessTitle.Text = L(paused ? "Paused" : role == CastRole.Receiving ? "ConnectingBanner" :
            receiverState.Phase == ReceiverUiPhase.Ready ? "Ready" : "ReceiverPhase" + receiverState.Phase);
        if (role == CastRole.Receiving && video.IsAudioOnly)
            ReadinessTitle.Text = L("ReceivingAudio");
        StopIncomingAudio.Content = L("Stop");
        StopIncomingAudio.Visibility = role == CastRole.Receiving && video.IsAudioOnly
            ? Visibility.Visible : Visibility.Collapsed;
        StopIncomingAudio.IsEnabled = !closing && !stoppingIncomingAudio && receiver is not null;
        ReadinessDetail.Text = L(paused ? "PauseReceiveHint" :
            role == CastRole.Receiving ? video.IsAudioOnly ? "AudioOnlyPlaybackHint" : "PreparingMedia" :
            receiverState.Phase == ReceiverUiPhase.Ready ? "Listening" :
            receiverState.Phase == ReceiverUiPhase.NoNetwork ? "ConnectNetwork" :
            receiverState.Phase == ReceiverUiPhase.Starting ? "OpeningListener" : ReceiverPresentation.ProblemKey(receiverState));
        if (role == CastRole.Receiving && video.IsAudioOnly)
            ReadinessDetail.Text += "\n" + L("StatisticsUnavailable");
        ReadyTint.Visibility = !paused && role == CastRole.Idle && receiverState.Phase == ReceiverUiPhase.Ready
            ? Visibility.Visible : Visibility.Collapsed;
        var showAddresses = !paused && receiverState.ListenerOpen && !receiverFaulted;
        AddressList.Visibility = showAddresses ? Visibility.Visible : Visibility.Collapsed;
        AddressHint.Text = L(paused ? "AddressUnavailableSending" : "AddressHint");
        AddressList.ItemsSource = showAddresses ? receiverState.Addresses.Select(endpoint =>
        {
            var parsed = EndpointText.Parse(endpoint);
            return new AddressRow(receiverState.AdapterLabels.TryGetValue(endpoint, out var label) ? label : L("LocalNetwork"),
                EndpointText.FormatLocalAddress(parsed.Address, parsed.Port), EndpointText.FormatLocalAddress(parsed.Address, parsed.Port, false));
        }).ToArray() : Array.Empty<AddressRow>();
        SettingsButton.IsEnabled = !closing && !picking && role == CastRole.Idle;
        ChooseSource.IsEnabled = SettingsButton.IsEnabled && settings.EnableVideo;
        ManualConnect.IsEnabled = CanSend;
        RenderDevices();
        var playing = !video.IsAudioOnly && (video.HasDecodedVideo || showingVideo && role == CastRole.Receiving);
        UpdateStatisticsVisibility();
        if (role == CastRole.Receiving)
        {
            currentDialog?.Hide();
            pickerCancellation?.Cancel();
        }
        if (showingVideo == playing) return;
        showingVideo = playing;
        HomePage.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
        PlayerInput.IsTabStop = playing;
        if (playing)
        {
            Diagnostic($"Receiver video surface exposed: decodedFrames={video.DecodedFrames}, presentedFrames={video.PresentedFrames}, orientation={video.Presentation}");
            presenterBeforePlayback = AppWindow.Presenter;
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            Activate();
            PlayerInput.Focus(FocusState.Programmatic);
        }
        else
        {
            if (presenterBeforePlayback is not null)
                AppWindow.SetPresenter(presenterBeforePlayback);
            presenterBeforePlayback = null;
            ChooseSource.Focus(FocusState.Programmatic);
        }
    }

    private void WindowRoot_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        FitStatisticsPanel();
        var stacked = args.NewSize.Width < 900;
        Cards.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(ReceiveCard, stacked ? 0 : 1);
        Grid.SetRow(ReceiveCard, stacked ? 1 : 0);
    }

    private void UpdateTitleBar() => AppWindow.TitleBar.PreferredTheme =
        new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast ? TitleBarTheme.UseDefaultAppMode :
        WindowRoot.ActualTheme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;

    private void SetSource(CaptureSource selected)
    {
        selected.EnsureAvailable();
        sourceClosedNotice.Dispose();
        var previous = source;
        source = selected;
        if (!ReferenceEquals(previous, selected)) previous?.Dispose();
        sourceClosedNotice = selected.Closed.Register(() => DispatcherQueue.TryEnqueue(() =>
        {
            if (closing || !ReferenceEquals(source, selected)) return;
            RefreshSourceLabel();
            RenderDevices();
            ManualConnect.IsEnabled = CanSend;
        }));
        RefreshSourceLabel();
        RenderDevices();
        ManualConnect.IsEnabled = CanSend;
    }

    private async void StopIncomingAudio_Click(object sender, RoutedEventArgs args)
    {
        if (closing || stoppingIncomingAudio || roles.Role != CastRole.Receiving || !video.IsAudioOnly) return;
        var current = receiver;
        if (current is null)
        {
            Report(new InvalidOperationException("The receiver is unavailable."));
            return;
        }

        stoppingIncomingAudio = true;
        Render();
        try { await current.DisconnectAsync(); }
        catch (Exception error) { Report(error); }
        finally
        {
            stoppingIncomingAudio = false;
            if (!closing) Render();
        }
    }

    private async void ChooseSource_Click(object sender, RoutedEventArgs args)
    {
        await PickSourceAsync();
    }

    private async Task PickSourceAsync()
    {
        if (closing || picking || roles.Role != CastRole.Idle || !settings.EnableVideo) return;
        picking = true;
        pickerFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pickerCancellation = cancelled;
        Render();
        try
        {
            var owner = WinRT.Interop.WindowNative.GetWindowHandle(this);
            CaptureSource? selected;
            if (CaptureSource.SupportsNativePicker(owner))
                selected = await NativeSourcePicker.PickAsync(owner, cancelled.Token);
            else
            {
                Diagnostic("Native capture-item handle interop is unavailable; using the compatibility visual chooser.");
                var targets = CaptureSource.Enumerate(owner);
                await using var picker = new SourcePicker(targets, source,
                    () => SourcePickerPolicy.CanSelect(cancelled.IsCancellationRequested, closing, roles.Role),
                    Diagnostic, WindowRoot.ActualHeight, WindowRoot.ActualWidth);
                await ShowDialogAsync(picker.Dialog);
                selected = picker.Selected;
            }
            if (selected is not null)
            {
                try
                {
                    if (SourcePickerPolicy.CanSelect(cancelled.IsCancellationRequested, closing, roles.Role))
                        SetSource(selected);
                }
                finally { if (!ReferenceEquals(source, selected)) selected.Dispose(); }
            }
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        catch (Exception error) { ReportAction(error, "ChooseSourceFailed"); }
        finally
        {
            picking = false;
            pickerCancellation = null;
            pickerFinished.TrySetResult();
            if (!closing) Render();
            if (!closing && roles.Role == CastRole.Idle) ChooseSource.Focus(FocusState.Programmatic);
        }
    }

    private async void DeviceAction_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            if (sender is not Button { Tag: ReceiverRow row } || !row.CanAct) return;
            if (row.IsActive)
            {
                if (outgoing is not null && (outgoing.Target.InstanceId is not null
                    ? outgoing.Target.InstanceId == row.CardKey : outgoing.Target.Key == row.Endpoint.Key)) StopSending();
            }
            else if (row.Group is { } group)
            {
                var candidate = row.SelectedAddress?.Candidate;
                await StartNearbySendingAsync(group, candidate);
            }
            else await StartSendingAsync(row.Endpoint);
        }
        catch (Exception error) { Report(error); }
    }

    private async Task StartSendingAsync(ReceiverEndpoint endpoint, Func<Task>? chooseSource = null)
    {
        if (chooseSource is not null && !isolated)
            throw new InvalidOperationException("Synthetic source selection is restricted to isolated self-tests.");
        if (sending is not null || !CanSend) return;
        if (endpoint.Busy || IsSelf(endpoint))
        {
            ReportAction(new ArgumentException("Destination is busy or is this receiver."), endpoint.Busy ? "ReceiverBusy" : "ChooseOtherDevice");
            return;
        }
        if (settings.EnableVideo && !HasCaptureSource)
        {
            await (chooseSource ?? PickSourceAsync)();
            if (sending is not null || !CanSend || settings.EnableVideo && !HasCaptureSource) return;
            // Discovery can veto a stale manual destination, but cannot give it an identity.
            var rejectionKey = ManualDestinationCheck.RejectionKey(endpoint, discovered, IsSelf);
            if (rejectionKey is not null)
            {
                ReportAction(new ArgumentException("Destination is busy or is this receiver."), rejectionKey);
                return;
            }
        }
        sending = SendAsync(endpoint);
        try { await sending; }
        finally { sending = null; }
    }

    private async Task StartNearbySendingAsync(ReceiverGroup group, ReceiverCandidate? candidate)
    {
        if (sending is not null || !CanSend) return;
        using var setup = new NearbyConnectionSetup(group, candidate, nearbyDirectory);
        var endpoint = setup.InitialEndpoint;
        if (IsSelf(endpoint))
        {
            ReportAction(new ArgumentException("Destination is this receiver."), "ChooseOtherDevice");
            return;
        }
        if (settings.EnableVideo && !HasCaptureSource)
        {
            await PickSourceAsync();
            if (sending is not null || !CanSend || settings.EnableVideo && !HasCaptureSource) return;
        }
        setup.ThrowIfNetworkChanged();
        setup.ThrowIfUnavailable();
        sending = SendAsync(endpoint, setup);
        try { await sending; }
        finally { sending = null; }
    }

    private async Task SendAsync(ReceiverEndpoint endpoint, NearbyConnectionSetup? nearbySetup = null)
    {
        using var lease = roles.TryAcquire(CastRole.Sending);
        if (lease is null)
        {
            ReportAction(new InvalidOperationException("An incoming cast has already started."), "IncomingAlreadyStarted");
            return;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        (SenderLiveAuthority Authority, SenderLiveAuthority.CastToken CastToken)? liveCast = null;
        try
        {
            if (liveAuthority is not null)
                liveCast = (liveAuthority, liveAuthority.BeginCast(stop.Token));
            activeLiveCast = liveCast;
            sendStop = stop;
            outgoing = new(endpoint);
            Problem.IsOpen = false;
            Render();
            ReceiverList.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
            var selectedSettings = settings.EnableVideo ? settings : settings with { ShowPlaybackStatistics = false };
            selectedSettings.Validate();
            await StopReceiverAsync();
            var selected = selectedSettings.EnableVideo
                ? source ?? throw new InvalidOperationException("Choose a display or window first.") : null;
            if (selectedSettings.MaxSize == CaptureSettings.OriginalSize)
                ValidateCaptureSizeSelection(selectedSettings.MaxSize, SourceLongEdge(selected));
            Diagnostic($"Sender starting: target={endpoint.Key}; source={(selected is null ? "audio output" : selected.IsWindow ? "window" : "display")}; " +
                $"captureSize={(selected is null ? "disabled" : $"{selected.Item.Size.Width}x{selected.Item.Size.Height}")}; " +
                $"settings={JsonSerializer.Serialize(selectedSettings, CaptureSettingsJsonContext.Default.CaptureSettings)}");
            await Task.Run(async () =>
            {
                await using var outgoingVideo = selected is null ? null : new WorkerVideoSource(Environment.ProcessPath ??
                    throw new IOException("Cannot locate the capture worker executable."), selected, selectedSettings, Diagnostic);
                if (peerSelfTestAudioFactory is not null && !isolated)
                    throw new InvalidOperationException("Synthetic peer audio is restricted to isolated self-tests.");
                await using IAudioSource? audio = selectedSettings.EnableAudio
                    ? peerSelfTestAudioFactory?.Invoke() ?? new WindowsAudioSource(selectedSettings.AudioCodec) : null;
                string OutgoingParameters()
                {
                    if (outgoingVideo is null) return "";
                    var codec = selectedSettings.VideoCodec switch
                    {
                        "h264" => "H.264", "h265" => "H.265 (HEVC)", "av1" => "AV1",
                        _ => throw new NotSupportedException("Unsupported video codec.")
                    };
                    var (width, height) = outgoingVideo.OutputSize;
                    var parameters = $"{codec} - {width.ToString(CultureInfo.InvariantCulture)} x {height.ToString(CultureInfo.InvariantCulture)}";
                    return outgoingVideo.ColorFormat.Hdr10 ? parameters + " - HDR10" : parameters;
                }
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(sendStop, stop) || outgoing is null) return;
                    outgoing = outgoing with
                    {
                        Parameters = OutgoingParameters(), Encoder = outgoingVideo?.EncoderName ?? ""
                    };
                    RenderDevices();
                });
                stop.Token.ThrowIfCancellationRequested();
                try
                {
                    await new SenderSession(telemetryReports, liveTelemetry: liveTelemetry)
                    {
                        NearbySetup = nearbySetup,
                        ReceiverConfirmed = confirmed => DispatcherQueue.TryEnqueue(() =>
                        {
                            if (closing || stop.IsCancellationRequested || !ReferenceEquals(sendStop, stop) || outgoing is null) return;
                            outgoing = outgoing with { Target = confirmed };
                            RenderDevices();
                        })
                    }.RunAsync(endpoint, selectedSettings, outgoingVideo,
                    text =>
                    {
                        Diagnostic($"Sender state: {text}");
                        if (text.StartsWith("Recovery transport timing:", StringComparison.Ordinal) ||
                            text.StartsWith("Recovery pressure timing:", StringComparison.Ordinal)) return;
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (!closing && ReferenceEquals(sendStop, stop) && outgoing is not null)
                            {
                                outgoing = outgoing.ApplyStatus(text) with
                                {
                                    Encoder = outgoingVideo?.EncoderName ?? "",
                                    Parameters = OutgoingParameters()
                                };
                                RenderDevices();
                            }
                        });
                    }, stop.Token, audio, liveCast: liveCast);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    throw new IOException($"{error.Message}\nSender video: {outgoingVideo?.Statistics ?? "disabled"}\n" +
                        $"Diagnostic log: {diagnosticLogPath ?? "unavailable in this isolated test"}", error);
                }
                finally { Diagnostic($"Sender session ended: video={outgoingVideo?.Statistics ?? "disabled"}"); }
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            RetireLiveCast(liveCast);
        }
        catch (Exception error)
        {
            RetireLiveCast(liveCast);
            ReportAction(error, error is UiActionException action ? action.Key :
                error is UncappedFpsUnavailableException ||
                error.InnerException is UncappedFpsUnavailableException ? "UncappedFpsUnavailable" :
                VideoSyncNegotiationException.Contains(error) ? "SyncVideoToAudioUnavailable" :
                VideoSyncEncoderException.Contains(error) ? "RetryAction" : "SendingFailed");
        }
        finally
        {
            RetireLiveCast(liveCast);
            sendStop = null;
            outgoing = null;
            lease.Dispose();
            if (!closing) await StartReceiverAsync();
        }
    }

    private void RetireLiveCast((SenderLiveAuthority Authority, SenderLiveAuthority.CastToken CastToken)? liveCast)
    {
        if (liveCast is not { } retiring) return;
        retiring.Authority.RetireCast(retiring.CastToken);
        if (activeLiveCast is { } current && ReferenceEquals(current.Authority, retiring.Authority) &&
            ReferenceEquals(current.CastToken, retiring.CastToken))
            activeLiveCast = null;
    }

    private void StopSending()
    {
        RetireLiveCast(activeLiveCast);
        if (outgoing is null) return;
        outgoing = outgoing.ApplyStatus("Stopping");
        RenderDevices();
        sendStop?.Cancel();
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (currentDialog is not null || closing || roles.Role != CastRole.Idle) return ContentDialogResult.None;
        currentDialog = dialog;
        dialog.XamlRoot = WindowRoot.XamlRoot;
        dialog.FlowDirection = HomePage.FlowDirection;
        try { return await dialog.ShowAsync(); }
        finally { currentDialog = null; }
    }

    private async void ManualConnect_Click(object sender, RoutedEventArgs args)
    {
        var input = new TextBox { FlowDirection = FlowDirection.LeftToRight };
        var errorLabel = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(input);
        content.Children.Add(errorLabel);
        ReceiverEndpoint? target = null;
        var dialog = new ContentDialog
        {
            Content = content, DefaultButton = ContentDialogButton.Primary
        };
        string? validationKey = null;
        using var labels = strings.Bind(() =>
        {
            input.Header = InputHeader("ReceiverAddress");
            input.PlaceholderText = L("AddressExample");
            dialog.Title = L("ConnectReceiver");
            dialog.PrimaryButtonText = L("Send");
            dialog.CloseButtonText = L("Cancel");
            errorLabel.Text = validationKey is null ? "" : L(validationKey);
        });
        dialog.PrimaryButtonClick += (_, click) =>
        {
            try
            {
                validationKey = "AddressValidation";
                target = EndpointText.Parse(input.Text);
                if (IsSelf(target))
                {
                    validationKey = "OwnAddress";
                    throw new ArgumentException("Self-receiver endpoint rejected.");
                }
            }
            catch (ArgumentException) { errorLabel.Text = L(validationKey!); click.Cancel = true; }
        };
        try
        {
            if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && target is not null)
                await StartSendingAsync(target);
        }
        catch (Exception error) { Report(error); }
    }

    private void CopyAddress_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string endpoint }) return;
        try
        {
            var data = new DataPackage();
            data.SetText(endpoint);
            Clipboard.SetContent(data);
            var parsed = EndpointText.Parse(endpoint);
            copiedEndpoint = EndpointText.FormatLocalAddress(parsed.Address, parsed.Port);
            AddressFeedback.Text = L("CopiedAddress", strings.LeftToRight(copiedEndpoint));
        }
        catch (Exception error) { ReportAction(error, "CopyFailed"); }
    }

    private async void Settings_Click(object sender, RoutedEventArgs args)
    {
        try { await ShowSharingSettingsAsync(); }
        catch (Exception error) { ReportAction(error, "SettingsUnavailable"); }
    }

    private async Task<CodecSelection> ReadCodecSelectionAsync()
    {
        var selectedSource = source;
        CodecSelection selection;
        try
        {
            selection = await Task.Run(() => new CodecSelection(
                WindowsVideoSource.ReadCaptureAdapterVendorId(), selectedSource?.ReadColor(Diagnostic).Hdr));
        }
        catch (Exception error)
        {
            throw new IOException($"Could not read capture adapter/display metadata for codec choices. No compatibility assumption was made. {error.Message}", error);
        }
        if (!ReferenceEquals(selectedSource, source))
            throw new UiActionException("SourceChanged");
        return selection;
    }

    private async Task ShowSharingSettingsAsync()
    {
        CodecSelection? codecSelection = null;
        if (settings.EnableVideo)
        {
            try { codecSelection = await ReadCodecSelectionAsync(); }
            catch (Exception error) { ReportAction(error, "SettingsUnavailable"); }
        }
        await ShowSharingSettingsDialogAsync(codecSelection, ReadCodecSelectionAsync);
    }

    private static int? SourceLongEdge(CaptureSource? selected)
    {
        if (selected is null || selected.Closed.IsCancellationRequested) return null;
        var size = selected.Item.Size;
        return Math.Max(size.Width, size.Height);
    }

    private static void ValidateCaptureSizeSelection(int maxSize, int? sourceLongEdge)
    {
        if (maxSize == CaptureSettings.OriginalSize && !CaptureSettings.IsOriginalSizeAvailable(sourceLongEdge))
            throw new UiActionException("OriginalSizeUnavailable");
    }

    private async Task ShowSharingSettingsDialogAsync(CodecSelection? codecSelection, Func<Task<CodecSelection>> refreshSelection)
    {
        var sourceLongEdge = settings.EnableVideo ? SourceLongEdge(source) : null;
        var savedMaxSize = settings.MaxSize;
        ComboBoxItem[] SizeItems(int selected) => CaptureSettings.SizeChoices(savedMaxSize, selected, sourceLongEdge)
            .Select(cap => new ComboBoxItem
            {
                Tag = cap, IsEnabled = cap != CaptureSettings.OriginalSize || CaptureSettings.IsOriginalSizeAvailable(sourceLongEdge)
            }).ToArray();
        var size = new ComboBox
        {
            Name = "MaximumDimensionInput", ItemsSource = SizeItems(settings.MaxSize),
            SelectedValuePath = nameof(ComboBoxItem.Tag), SelectedValue = settings.MaxSize,
            HorizontalAlignment = HorizontalAlignment.Stretch, FlowDirection = FlowDirection.LeftToRight
        };
        void RefreshSizeLabels()
        {
            size.Header = InputHeader("MaximumDimension");
            foreach (var item in size.Items.Cast<ComboBoxItem>())
                item.Content = item.Tag is CaptureSettings.OriginalSize
                    ? (item.IsEnabled ? L("OriginalSize") : L("OriginalSizeUnavailable"))
                    : $"{((int)item.Tag).ToString(strings.Culture)} {L("UnitPixels")}";
        }
        void RefreshSizeChoices(int? currentLongEdge)
        {
            if (sourceLongEdge == currentLongEdge || size.SelectedValue is not int selectedSize) return;
            sourceLongEdge = currentLongEdge;
            size.ItemsSource = SizeItems(selectedSize);
            size.SelectedValue = selectedSize;
            RefreshSizeLabels();
        }
        size.DropDownOpened += (_, _) => RefreshSizeChoices(SourceLongEdge(source));
        var fps = new ComboBox
        {
            Name = "VideoFpsInput",
            ItemsSource = CaptureSettings.FpsPresets.Append(settings.MaxFps).Distinct().Order()
                .Select(cap => new ComboBoxItem { Tag = cap }).ToArray(),
            SelectedValuePath = nameof(ComboBoxItem.Tag), SelectedValue = settings.MaxFps,
            HorizontalAlignment = HorizontalAlignment.Stretch, FlowDirection = FlowDirection.LeftToRight
        };
        var bitrate = new ComboBox
        {
            Name = "VideoBitrateInput",
            ItemsSource = Enumerable.Range(1, 30).Select(mbps => mbps * 1_000_000).Append(settings.VideoBitrate)
                .Distinct().Order().Select(value => new ComboBoxItem { Tag = value }).ToArray(),
            SelectedValuePath = nameof(ComboBoxItem.Tag), SelectedValue = settings.VideoBitrate,
            HorizontalAlignment = HorizontalAlignment.Stretch, FlowDirection = FlowDirection.LeftToRight
        };
        var codec = new ComboBox { Name = "VideoCodecInput", ItemsSource = codecSelection?.Choices, FlowDirection = FlowDirection.LeftToRight,
            DisplayMemberPath = nameof(CodecChoice.Label), SelectedItem = codecSelection?.Find(settings.VideoCodec),
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var orientation = new ComboBox { Name = "ReceiverOrientationInput", ItemsSource = new[] { L("Auto"), L("Landscape"), L("Portrait") },
            SelectedIndex = settings.ReceiverOrientation switch { "landscape" => 1, "portrait" => 2, _ => 0 }, HorizontalAlignment = HorizontalAlignment.Stretch };
        var mode = new ComboBox
        {
            Name = "CastingModeInput", ItemsSource = Enumerable.Range(0, 3).Select(index => new ComboBoxItem { Tag = index }).ToArray(),
            SelectedValuePath = nameof(ComboBoxItem.Tag), SelectedValue = !settings.EnableVideo ? 1 : settings.EnableAudio ? 2 : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var audioHint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var playbackStats = new CheckBox { IsChecked = settings.ShowPlaybackStatistics };
        var syncVideoToAudio = new CheckBox { Name = "SyncVideoToAudioInput", IsChecked = settings.SyncVideoToAudio };
        var syncVideoToAudioHint = new TextBlock { Name = "SyncVideoToAudioHint", TextWrapping = TextWrapping.Wrap };
        var audioCodecChoices = new List<ComboBoxItem>
        {
            new() { Tag = "opus", Content = "Opus" },
            new() { Tag = "raw", Content = "PCM" }
        };
        var audioCodec = new ComboBox
        {
            Name = "AudioCodecInput",
            ItemsSource = audioCodecChoices,
            SelectedValuePath = nameof(ComboBoxItem.Tag), SelectedValue = settings.AudioCodec,
            HorizontalAlignment = HorizontalAlignment.Stretch, FlowDirection = FlowDirection.LeftToRight
        };
        var videoHeading = new TextBlock { FontSize = 20, TextWrapping = TextWrapping.Wrap };
        var audioHeading = new TextBlock { FontSize = 20, TextWrapping = TextWrapping.Wrap };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHeadingLevel(videoHeading,
            Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHeadingLevel(audioHeading,
            Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        var videoGroup = new StackPanel { Name = "VideoSettingsGroup", Spacing = 12 };
        var audioGroup = new StackPanel { Name = "AudioSettingsGroup", Spacing = 12 };
        foreach (var element in new FrameworkElement[] { videoHeading, codec, size, fps, bitrate, orientation,
            playbackStats, syncVideoToAudio, syncVideoToAudioHint })
            videoGroup.Children.Add(element);
        foreach (var element in new FrameworkElement[] { audioHeading, audioCodec, audioHint })
            audioGroup.Children.Add(element);
        var remoteLive = new CheckBox { Name = "RemoteLiveTelemetryInput", IsChecked = settings.AllowRemoteLiveTelemetry };
        var remoteLiveWarning = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var remoteRecordNotice = new TextBlock { Name = "RemoteLiveRecordNotice", TextWrapping = TextWrapping.Wrap };
        var remoteRecordAccept = new Button { Name = "RemoteLiveRecordAccept" };
        var remoteRecordGranted = new TextBlock { Name = "RemoteLiveRecordGranted", TextWrapping = TextWrapping.Wrap };
        var remoteLiveStatus = new TextBlock { Name = "RemoteLiveTelemetryStatus", TextWrapping = TextWrapping.Wrap };
        var remoteConsent = new CaptureSettings.RemoteLiveConsentDraft(settings);
        string? settingsErrorKey = !settings.EnableVideo ? null : codecSelection is null ? "SettingsUnavailable" :
            string.IsNullOrEmpty(codecSelection.SavedSelectionMessage(settings.VideoCodec)) ? null : "SavedCodecUnavailable";
        string? settingsErrorDetail = null;
        var errorLabel = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = 12, Padding = new Thickness(0, 0, 16, 0) };
        foreach (var element in new FrameworkElement[] { mode, videoGroup, audioGroup, remoteLive, remoteLiveWarning, remoteRecordNotice,
            remoteRecordAccept, remoteRecordGranted, remoteLiveStatus, errorLabel })
            content.Children.Add(element);
        var dialog = new ContentDialog
        {
            Content = new ScrollViewer { Content = content }, DefaultButton = ContentDialogButton.Primary
        };
        void UpdateAudioHint() => audioHint.Text = L("AudioSourceOutput") + "\n" + L("SendAudio") +
            (mode.SelectedIndex == 1 ? "\n" + L("StatisticsUnavailable") : "");
        void RefreshRemoteLiveStatus() => remoteLiveStatus.Text = L("RemoteLiveEndpoint", LiveTelemetryEndpoint());
        void RefreshSettingsLabels()
        {
            mode.Header = InputHeader("CastingMode");
            foreach (var item in mode.Items.Cast<ComboBoxItem>())
                item.Content = L(item.Tag switch { 0 => "VideoOnly", 1 => "AudioOnly", _ => "VideoAndAudio" });
            RefreshSizeLabels();
            fps.Header = InputHeader("MaximumFPS");
            foreach (var item in fps.Items.Cast<ComboBoxItem>())
                item.Content = item.Tag is 0 ? L("UncappedDefault") :
                    $"{((int)item.Tag).ToString(strings.Culture)} {L("UnitFrames")}";
            bitrate.Header = InputHeader("Statistics_videoBitrate");
            foreach (var item in bitrate.Items.Cast<ComboBoxItem>())
                item.Content = $"{((int)item.Tag / 1_000_000m).ToString(strings.Culture)} Mbps";
            codec.Header = InputHeader("VideoCodec");
            videoHeading.Text = L("ChannelVideo");
            audioHeading.Text = L("ChannelAudio");
            audioCodec.Header = InputHeader("AudioCodec");
            orientation.Header = InputHeader("ReceiverOrientation");
            var selectedIndex = orientation.SelectedIndex;
            orientation.ItemsSource = new[] { L("Auto"), L("Landscape"), L("Portrait") };
            orientation.SelectedIndex = selectedIndex;
            UpdateAudioHint();
            playbackStats.Content = L("ShowStatistics");
            syncVideoToAudio.Content = L("SyncVideoToAudio");
            syncVideoToAudioHint.Text = L("SyncVideoToAudioHint");
            remoteLive.Content = L(remoteConsent.DiagnosticRecordsAccepted ? "RemoteLiveDiagnosticsConsent" : "RemoteLiveConsent");
            remoteLiveWarning.Text = L("RemoteLiveWarning");
            remoteRecordNotice.Text = L("RemoteLiveRecordNotice");
            remoteRecordAccept.Content = L("RemoteLiveRecordAccept");
            remoteRecordGranted.Text = L("RemoteLiveRecordGranted");
            remoteRecordAccept.Visibility = remoteConsent.TelemetryAllowed && !remoteConsent.DiagnosticRecordsAccepted
                ? Visibility.Visible : Visibility.Collapsed;
            remoteRecordGranted.Visibility = remoteConsent.TelemetryAllowed && remoteConsent.DiagnosticRecordsAccepted
                ? Visibility.Visible : Visibility.Collapsed;
            RefreshRemoteLiveStatus();
            dialog.Title = L("SharingSettings");
            dialog.PrimaryButtonText = L("Save");
            dialog.SecondaryButtonText = L("TelemetryReports");
            dialog.CloseButtonText = L("Cancel");
            errorLabel.Text = settingsErrorKey is null ? "" :
                L(settingsErrorKey) +
                (settingsErrorDetail is null ? "" : "\n" + L("TechnicalDetails", strings.LeftToRight(settingsErrorDetail)));
        }
        remoteLive.Checked += (_, _) =>
        {
            remoteConsent.SetTelemetryAllowed(true);
            RefreshSettingsLabels();
        };
        remoteLive.Unchecked += (_, _) =>
        {
            remoteConsent.SetTelemetryAllowed(false);
            RefreshSettingsLabels();
        };
        remoteRecordAccept.Click += (_, _) =>
        {
            if (remoteLive.IsChecked != true) return;
            remoteConsent.AcceptDiagnosticRecords();
            RefreshSettingsLabels();
        };
        using var labels = strings.Bind(RefreshSettingsLabels);
        var cancelled = false;
        dialog.CloseButtonClick += (_, _) => cancelled = true;
        dialog.Closing += (_, closingArgs) =>
        {
            if (closingArgs.Result != ContentDialogResult.Primary) cancelled = true;
        };
        void UpdateModeControls()
        {
            var videoEnabled = mode.SelectedIndex is 0 or 2;
            var audioEnabled = mode.SelectedIndex is 1 or 2;
            if (videoEnabled) RefreshSizeChoices(SourceLongEdge(source));
            foreach (var element in new Control[] { size, fps, bitrate, codec, orientation })
                element.IsEnabled = videoEnabled;
            videoGroup.Visibility = videoEnabled ? Visibility.Visible : Visibility.Collapsed;
            audioGroup.Visibility = audioEnabled ? Visibility.Visible : Visibility.Collapsed;
            audioCodec.IsEnabled = audioEnabled;
            playbackStats.IsEnabled = videoEnabled;
            syncVideoToAudio.IsEnabled = videoEnabled && audioEnabled;
            audioHint.Visibility = audioEnabled ? Visibility.Visible : Visibility.Collapsed;
            UpdateAudioHint();
            if (!videoEnabled && settingsErrorKey is ("SavedCodecUnavailable" or "SettingsUnavailable" or "OriginalSizeUnavailable"))
            {
                settingsErrorKey = null;
                settingsErrorDetail = null;
                errorLabel.Text = "";
            }
        }
        var loadingCodecs = false;
        mode.SelectionChanged += async (_, _) =>
        {
            UpdateModeControls();
            if (mode.SelectedIndex is not (0 or 2) || codecSelection is not null || loadingCodecs) return;
            loadingCodecs = true;
            try
            {
                var selection = await refreshSelection();
                if (cancelled || mode.SelectedIndex is not (0 or 2)) return;
                codecSelection = selection;
                codec.ItemsSource = selection.Choices;
                codec.SelectedItem = selection.Find(settings.VideoCodec);
                settingsErrorKey = string.IsNullOrEmpty(selection.SavedSelectionMessage(settings.VideoCodec)) ? null : "SavedCodecUnavailable";
                RefreshSettingsLabels();
            }
            catch (Exception error)
            {
                if (cancelled || mode.SelectedIndex is not (0 or 2))
                {
                    Diagnostic($"Video codec choices could not load after the dialog mode/lifetime changed: {error}");
                    return;
                }
                settingsErrorKey = "SettingsUnavailable";
                settingsErrorDetail = error.Message;
                RefreshSettingsLabels();
                ReportAction(error, settingsErrorKey);
            }
            finally { loadingCodecs = false; }
        };
        UpdateModeControls();
        dialog.PrimaryButtonClick += async (_, click) =>
        {
            var deferral = click.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            mode.IsEnabled = false;
            var sizeWasEnabled = size.IsEnabled;
            size.IsEnabled = false;
            var restoreLiveTelemetry = false;
            try
            {
                var videoEnabled = mode.SelectedIndex is 0 or 2;
                var audioEnabled = mode.SelectedIndex is 1 or 2;
                if (!videoEnabled && !audioEnabled)
                    throw new UiActionException("ChooseCastingMode");
                var selectedAudioCodec = settings.AudioCodec;
                if (audioEnabled)
                {
                    if (audioCodec.SelectedValue is not string selected || selected is not ("opus" or "raw"))
                        throw new UiActionException("AudioSettingsValidation");
                    selectedAudioCodec = selected;
                }
                CaptureSettings next;
                if (videoEnabled)
                {
                    var requested = codec.SelectedItem as CodecChoice;
                    codecSelection = await refreshSelection();
                    if (cancelled)
                    {
                        click.Cancel = true;
                        return;
                    }
                    codec.ItemsSource = codecSelection.Choices;
                    codec.SelectedItem = requested is null ? null : codecSelection.Find(requested.Codec);
                    var videoCodec = codecSelection.ValidateSelection(requested);
                    var receiverOrientation = orientation.SelectedIndex switch
                    {
                        0 => "auto", 1 => "landscape", 2 => "portrait",
                        _ => throw new ArgumentException("Choose a receiver orientation before saving.")
                    };
                    var currentLongEdge = SourceLongEdge(source);
                    RefreshSizeChoices(currentLongEdge);
                    if (size.SelectedValue is not int maxSize || bitrate.SelectedValue is not int bits ||
                        fps.SelectedValue is not int cap)
                        throw new UiActionException("SettingsValidation");
                    ValidateCaptureSizeSelection(maxSize, currentLongEdge);
                    next = new CaptureSettings(maxSize, cap, bits, audioEnabled,
                        receiverOrientation, videoCodec, playbackStats.IsChecked == true);
                }
                else
                {
                    next = settings with { EnableVideo = false, EnableAudio = true,
                        ShowPlaybackStatistics = settings.ShowPlaybackStatistics };
                }
                next = next with
                {
                    AudioCodec = selectedAudioCodec,
                    SyncVideoToAudio = syncVideoToAudio.IsChecked == true
                };
                next = remoteConsent.Apply(next);
                next.Validate();
                if (!next.AllowRemoteLiveTelemetry)
                {
                    restoreLiveTelemetry = settings.AllowRemoteLiveTelemetry && liveTelemetryListener is { IsRunning: true };
                    await StopLiveTelemetryAsync();
                    if (cancelled)
                    {
                        click.Cancel = true;
                        return;
                    }
                    if (videoEnabled)
                    {
                        var currentLongEdge = SourceLongEdge(source);
                        RefreshSizeChoices(currentLongEdge);
                        ValidateCaptureSizeSelection(next.MaxSize, currentLongEdge);
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                File.WriteAllText(SettingsPath + ".tmp", JsonSerializer.Serialize(next, CaptureSettingsJsonContext.Default.CaptureSettings));
                File.Move(SettingsPath + ".tmp", SettingsPath, true);
                settings = next;
                restoreLiveTelemetry = false;
                await ReconcileLiveTelemetryAsync();
                RefreshSourceLabel();
                Render();
            }
            catch (Exception error)
            {
                settingsErrorKey = error is UiActionException action ? action.Key :
                    error is ArgumentException ? "SettingsValidation" : "RetryAction";
                settingsErrorDetail = error is ArgumentException ? null : error.Message;
                RefreshSettingsLabels();
                ReportAction(error, settingsErrorKey!);
                click.Cancel = true;
            }
            finally
            {
                try
                {
                    if (restoreLiveTelemetry) await ReconcileLiveTelemetryAsync();
                }
                finally
                {
                    dialog.IsPrimaryButtonEnabled = true;
                    mode.IsEnabled = true;
                    size.IsEnabled = sizeWasEnabled;
                    deferral.Complete();
                }
            }
        };
        liveTelemetryEndpointChanged += RefreshRemoteLiveStatus;
        try
        {
            if (await ShowDialogAsync(dialog) == ContentDialogResult.Secondary)
                await ShowTelemetryReportsAsync();
        }
        finally { liveTelemetryEndpointChanged -= RefreshRemoteLiveStatus; }
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            settings = CaptureSettings.ReadSaved(File.ReadAllText(SettingsPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            ReportAction(error, "SavedSettingsFailed");
        }
    }

    private async void Help_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var content = new StackPanel { Spacing = 12 };
            var body = new TextBlock { TextWrapping = TextWrapping.Wrap };
            content.Children.Add(body);
            var support = new HyperlinkButton
            {
                NavigateUri = new Uri("https://redraincast.redrain.ccwu.cc/support/")
            };
            content.Children.Add(support);
            var privacy = new HyperlinkButton
            {
                NavigateUri = new Uri("https://redraincast.redrain.ccwu.cc/privacy/")
            };
            content.Children.Add(privacy);
            var dialog = new ContentDialog
            {
                Content = new ScrollViewer { Content = content }
            };
            using var labels = strings.Bind(() =>
            {
                body.Text = L("HelpBody") + "\n\n" + L("MediaModeHelp");
                support.Content = L("HelpSupport");
                privacy.Content = L("PrivacyPolicy");
                dialog.Title = L("TrustedNetworkTitle");
                dialog.CloseButtonText = L("Close");
            });
            await ShowDialogAsync(dialog);
        }
        catch (Exception error) { Report(error); }
    }

    private void Root_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        bool Down(Windows.System.VirtualKey key) =>
            (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
#if DEBUG
        if (Down(Windows.System.VirtualKey.Control) && Down(Windows.System.VirtualKey.Shift) &&
            (args.Key is >= Windows.System.VirtualKey.Number0 and <= Windows.System.VirtualKey.Number3 ||
                args.Key == Windows.System.VirtualKey.Number9))
        {
            args.Handled = true;
            if (args.KeyStatus.WasKeyDown) return;
            _ = HandleVideoCutKeyAsync(args.Key);
            return;
        }
#endif
        var editing = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(WindowRoot.XamlRoot) is TextBox or PasswordBox or RichEditBox;
        var modified = Down(Windows.System.VirtualKey.Control) || Down(Windows.System.VirtualKey.Menu) ||
            Down(Windows.System.VirtualKey.LeftWindows) || Down(Windows.System.VirtualKey.RightWindows);
        var key = args.Key switch
        {
            Windows.System.VirtualKey.Enter => ConsoleKey.Enter,
            Windows.System.VirtualKey.F => ConsoleKey.F,
            Windows.System.VirtualKey.Escape => ConsoleKey.Escape,
            _ => (ConsoleKey?)null
        };
        var action = PlaybackShortcuts.Evaluate(key, video.IsPlaying && !video.IsAudioOnly,
            AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen, editing, modified);
        if (action == FullscreenAction.None) return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown)
        {
            if (action == FullscreenAction.Exit && presenterBeforePlayback is { Kind: not AppWindowPresenterKind.FullScreen })
                AppWindow.SetPresenter(presenterBeforePlayback);
            else
                AppWindow.SetPresenter(action == FullscreenAction.Enter ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
        }
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closing) return;
        args.Cancel = true;
        closing = true;
        RetireLiveCast(activeLiveCast);
        currentDialog?.Hide();
        liveTelemetryListener?.Stop();
        lifetime.Cancel();
        StopSending();
        try
        {
            if (startup is not null) await startup;
            if (pickerFinished is not null) await pickerFinished.Task;
            if (sending is not null) await sending;
            await StopLiveTelemetryAsync();
            await StopReceiverAsync();
            await discovery;
            if (telemetryReports is not null)
            {
                await telemetryReports.DisposeAsync();
                telemetryReports = null;
            }
            Close();
        }
        catch (Exception error) { closing = false; Report(error); }
    }

    private static IEnumerable<FrameworkElement> SharingSettingsInputs(StackPanel panel) =>
        panel.Children.OfType<FrameworkElement>().SelectMany(element =>
            element is StackPanel group ? SharingSettingsInputs(group) : [element]);

    private async Task<string> VerifySharingSettingsAsync(CancellationToken token)
    {
        if (!isolated) throw new InvalidOperationException("Sharing settings verification requires an isolated app.");
        var originalSettings = settings;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            settings = new CaptureSettings();
            await OpenDialogAsync();
            if (currentDialog is not { Content: ScrollViewer { Content: StackPanel settingsPanel } settingsScroll } settingsDialog ||
                !SharingSettingsInputs(settingsPanel).OfType<ComboBox>().Select(combo => combo.Name)
                    .SequenceEqual(new[] { "CastingModeInput", "VideoCodecInput", "MaximumDimensionInput", "VideoFpsInput", "VideoBitrateInput",
                        "ReceiverOrientationInput", "AudioCodecInput" }))
                throw new InvalidOperationException("Sharing settings must expose the expected casting, codec, size, FPS, bitrate and orientation selectors.");
            var inputs = SharingSettingsInputs(settingsPanel).ToArray();
            var sizeChoice = inputs.OfType<ComboBox>().Single(combo => combo.Name == "MaximumDimensionInput");
            var sourceLongEdge = SourceLongEdge(source);
            var expectedSizes = new[] { 0, 1280, 1920, 2560, 3840 }
                .Where(cap => cap == 1920 || sourceLongEdge is null ||
                    (cap == 0 ? sourceLongEdge <= 3840 : cap <= sourceLongEdge));
            if (sizeChoice.IsEditable || sizeChoice.SelectedValue is not 1920 ||
                !sizeChoice.Items.Cast<ComboBoxItem>().Select(item => (int)item.Tag)
                    .SequenceEqual(expectedSizes) ||
                sizeChoice.Items.Cast<ComboBoxItem>().Any(item => item.Tag is 0 && item.Content?.ToString() != L("OriginalSize")))
                throw new InvalidOperationException("The video size dropdown must offer the Android presets appropriate to the source with 1920 px selected by default.");
            var fpsChoice = inputs.OfType<ComboBox>().Single(combo => combo.Name == "VideoFpsInput");
            var bitrateChoice = inputs.OfType<ComboBox>().Single(combo => combo.Name == "VideoBitrateInput");
            var audioCodecChoice = inputs.OfType<ComboBox>().Single(combo => combo.Name == "AudioCodecInput");
            var modeChoice = inputs.OfType<ComboBox>().Single(combo => combo.Name == "CastingModeInput");
            var syncChoice = inputs.OfType<CheckBox>().Single(input => input.Name == "SyncVideoToAudioInput");
            if (syncChoice.IsChecked != false || syncChoice.IsEnabled)
                throw new InvalidOperationException("Video-to-audio sync must default off and be ineligible for a single track.");
            var videoGroup = settingsPanel.Children.OfType<StackPanel>().Single(group => group.Name == "VideoSettingsGroup");
            var audioGroup = settingsPanel.Children.OfType<StackPanel>().Single(group => group.Name == "AudioSettingsGroup");
            if (!videoGroup.Children.OfType<CheckBox>().Any(input => input.Name == "SyncVideoToAudioInput") ||
                !videoGroup.Children.OfType<TextBlock>().Any(input => input.Name == "SyncVideoToAudioHint"))
                throw new InvalidOperationException("Video-to-audio sync and its hint must appear inside the Video settings section.");
            if (audioCodecChoice.SelectedValue is not "opus" || audioGroup.Children.OfType<TextBox>().Any() ||
                !audioCodecChoice.Items.Cast<ComboBoxItem>().Select(item => (string)item.Tag).SequenceEqual(new[] { "opus", "raw" }))
                throw new InvalidOperationException("Audio must offer Opus by default and PCM, without a bitrate input.");
            audioCodecChoice.SelectedValue = "raw";
            modeChoice.SelectedValue = 2;
            syncChoice.IsChecked = true;
            foreach (var selectedMode in new[] { 0, 1, 2 })
            {
                modeChoice.SelectedValue = selectedMode;
                if (videoGroup.Visibility != (selectedMode is 0 or 2 ? Visibility.Visible : Visibility.Collapsed) ||
                    audioGroup.Visibility != (selectedMode is 1 or 2 ? Visibility.Visible : Visibility.Collapsed) ||
                    audioCodecChoice.SelectedValue is not "raw" ||
                    syncChoice.IsChecked != true || syncChoice.IsEnabled != (selectedMode == 2))
                    throw new InvalidOperationException("Disabled track settings must be hidden without losing unsaved audio preferences.");
            }
            if (fpsChoice.IsEditable ||
                !fpsChoice.Items.Cast<ComboBoxItem>().Select(item => (int)item.Tag).SequenceEqual(CaptureSettings.FpsPresets) ||
                fpsChoice.SelectedValue is not int defaultFps || defaultFps != 0 ||
                fpsChoice.Items.Cast<ComboBoxItem>().First().Content?.ToString() != L("UncappedDefault"))
                throw new InvalidOperationException("The FPS dropdown must offer Uncapped by default and positive presets up to 120.");
            if (bitrateChoice.IsEditable || bitrateChoice.SelectedValue is not 8_000_000 ||
                !bitrateChoice.Items.Cast<ComboBoxItem>().Select(item => (int)item.Tag)
                    .SequenceEqual(Enumerable.Range(1, 30).Select(mbps => mbps * 1_000_000)))
                throw new InvalidOperationException("The video bitrate dropdown must offer 1 through 30 Mbps and preserve the default.");
            bitrateChoice.SelectedValue = 30_000_000;
            if (bitrateChoice.SelectedValue is not 30_000_000)
                throw new InvalidOperationException("The bitrate dropdown could not select 30 Mbps.");
            fpsChoice.SelectedValue = 120;
            if (fpsChoice.SelectedValue is not int selectedFps || selectedFps != 120)
                throw new InvalidOperationException("The FPS dropdown could not select 120 FPS.");
            settingsScroll.MaxWidth = 280;
            settingsScroll.MaxHeight = 240;
            var telemetryWarning = inputs.OfType<TextBlock>().Single(text => text.Text == L("RemoteLiveWarning"));
            foreach (var direction in new[] { FlowDirection.LeftToRight, FlowDirection.RightToLeft })
            {
                settingsDialog.FlowDirection = direction;
                await Task.Delay(100, deadline.Token);
                settingsDialog.UpdateLayout();
                var scrollBar = FindVerticalScrollBar(settingsScroll);
                if (settingsScroll.ScrollableHeight <= 0 || settingsScroll.ScrollableWidth > 0.5 ||
                    scrollBar is not { Visibility: Visibility.Visible, ActualWidth: > 0 })
                    throw new InvalidOperationException($"Narrow Sharing settings did not lay out with vertical-only overflow ({direction}): " +
                        $"overflow={settingsScroll.ScrollableWidth}x{settingsScroll.ScrollableHeight}, scrollbar={scrollBar?.Visibility}/{scrollBar?.ActualWidth}.");
                var bar = Bounds(scrollBar);
                foreach (var input in new FrameworkElement[] { audioCodecChoice, telemetryWarning })
                {
                    var bounds = Bounds(input);
                    if (bounds.Width <= 0 || (direction == FlowDirection.LeftToRight
                            ? bounds.Right > bar.Left + 0.5
                            : bounds.Left < bar.Right - 0.5))
                        throw new InvalidOperationException($"Sharing settings content overlaps the vertical scrollbar ({direction}): content={bounds}, scrollbar={bar}.");
                }
            }
            await CloseDialogAsync();
            if (settings.SyncVideoToAudio)
                throw new InvalidOperationException("Closing settings without saving must not apply the video-to-audio sync draft.");
            settings = settings with { MaxSize = 1600, MaxFps = 47, VideoBitrate = 1_500_000, AudioCodec = "opus",
                SyncVideoToAudio = true };
            await OpenDialogAsync();
            if (currentDialog?.Content is not ScrollViewer { Content: StackPanel legacySettingsPanel } ||
                SharingSettingsInputs(legacySettingsPanel).OfType<ComboBox>().Single(combo => combo.Name == "VideoFpsInput") is not { IsEditable: false, SelectedValue: int legacyFps } legacyFpsChoice ||
                legacyFps != 47 || !legacyFpsChoice.Items.Cast<ComboBoxItem>().Select(item => (int)item.Tag)
                    .SequenceEqual(CaptureSettings.FpsPresets.Append(47).Order()))
                throw new InvalidOperationException("The FPS dropdown did not preserve the saved custom cap alongside the common presets.");
            var savedInputs = SharingSettingsInputs(legacySettingsPanel).ToArray();
            var legacySize = savedInputs.OfType<ComboBox>().Single(combo => combo.Name == "MaximumDimensionInput");
            if (legacySize.SelectedValue is not 1600)
                throw new InvalidOperationException("The video size dropdown did not retain the saved custom cap.");
            if (savedInputs.OfType<CheckBox>().Single(input => input.Name == "SyncVideoToAudioInput").IsChecked != true)
                throw new InvalidOperationException("Opening settings must preserve the saved video-to-audio sync preference.");
            var legacyBitrate = savedInputs.OfType<ComboBox>().Single(combo => combo.Name == "VideoBitrateInput");
            if (legacyBitrate.SelectedValue is not 1_500_000 ||
                !legacyBitrate.Items.Cast<ComboBoxItem>().Select(item => (int)item.Tag)
                    .SequenceEqual(Enumerable.Range(1, 30).Select(mbps => mbps * 1_000_000).Append(1_500_000).Order()))
                throw new InvalidOperationException("The bitrate dropdown did not preserve the saved custom bitrate.");
            if (savedInputs.OfType<ComboBox>().Single(combo => combo.Name == "AudioCodecInput").SelectedValue is not "opus")
                throw new InvalidOperationException("Opening settings must preserve the explicitly saved audio codec.");
            await CloseDialogAsync();
            settings = settings with { AudioCodec = "raw", EnableAudio = true };
            await OpenDialogAsync();
            if (currentDialog?.Content is not ScrollViewer { Content: StackPanel rawSettingsPanel })
                throw new InvalidOperationException("The saved PCM settings dialog did not open.");
            var rawInputs = SharingSettingsInputs(rawSettingsPanel).ToArray();
            var rawCodec = rawInputs.OfType<ComboBox>().Single(combo => combo.Name == "AudioCodecInput");
            if (rawCodec.SelectedValue is not "raw")
                throw new InvalidOperationException("Opening settings must preserve the explicitly saved PCM codec.");
            await CloseDialogAsync();
            return "Narrow Sharing settings keep the audio codec and telemetry text clear of the vertical scrollbar in LTR and RTL. Settings group video/audio and hide disabled tracks without losing input; audio offers Opus by default and PCM without a bitrate input, and retains saved codecs; FPS defaults to Uncapped, allows 120 and preserves saved custom caps.";
        }
        finally
        {
            currentDialog?.Hide();
            settings = originalSettings;
        }

        static Windows.Foundation.Rect Bounds(FrameworkElement element) => element.TransformToVisual(null)
            .TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));

        static ScrollBar? FindVerticalScrollBar(DependencyObject root)
        {
            if (root is ScrollBar { Orientation: Orientation.Vertical } scrollBar) return scrollBar;
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                var child = VisualTreeHelper.GetChild(root, index);
                if (child is not ScrollContentPresenter && FindVerticalScrollBar(child) is { } bar) return bar;
            }
            return null;
        }

        async Task OpenDialogAsync()
        {
            if (currentDialog is not null) throw new InvalidOperationException("An unexpected dialog is already open.");
            Settings_Click(SettingsButton, new RoutedEventArgs());
            while (currentDialog is null) await Task.Delay(25, deadline.Token);
        }

        async Task CloseDialogAsync()
        {
            currentDialog!.Hide();
            while (currentDialog is not null) await Task.Delay(25, deadline.Token);
        }
    }

    internal async Task RunSharingSettingsSelfTestAsync(string reportFile)
    {
        var checks = new List<string>();
        string? failure = null;
        try { checks.Add(await VerifySharingSettingsAsync(CancellationToken.None)); }
        catch (Exception error) { failure = error.ToString(); }
        await File.WriteAllTextAsync(reportFile, JsonData.Text(JsonData.Object(
            ("passed", failure is null), ("checks", JsonData.Value(checks)), ("failure", failure),
            ("inputInjected", false), ("captureUsed", false), ("audioUsed", false), ("settingsPersisted", false)),
            indented: true));
    }

    internal async Task RunSelfTestAsync(string reportFile, DiagnosticLog? journal = null)
    {
        var checks = new List<string>();
        string? failure = null;
        var previousLog = diagnosticLog;
        var previousLogPath = diagnosticLogPath;
        diagnosticLog = journal;
        diagnosticLogPath = journal?.FilePath;
        var phase = "checking startup";
        void Phase(string next) { phase = next; Diagnostic($"UI self-test phase: {phase}"); }
        try
        {
            Phase("checking startup");
            await Task.Delay(250);
            if (receiver is null || ReadinessTitle.Text != L("Ready") || HomePage.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Startup did not show a ready listener on the home screen.");
            checks.Add("Automatic startup opens a real loopback listener and shows READY.");
            var displayedVersion = L("Version", AppVersion.Current().Label);
            if (VersionText.Text != displayedVersion)
                throw new InvalidOperationException($"Displayed version does not match the running app: expected {displayedVersion}.");
            checks.Add($"The displayed version matches the running app: {displayedVersion}.");
            if (AddressList.ItemsSource is not AddressRow[] addresses || addresses.Length != 1 ||
                !addresses[0].DisplayAddress.Contains(" : ", StringComparison.Ordinal) ||
                addresses[0].CanonicalAddress.Contains(' '))
                throw new InvalidOperationException("Endpoint display/copy formatting is incorrect.");
            checks.Add("Displayed endpoints contain spaces; clipboard values are canonical.");
            var original = receiver.Port;
            var retiredSelf = new ReceiverEndpoint(IPAddress.Loopback, original, "Retired self", false, instanceId);
            await InitializeAsync();
            if (receiver.Port != original) throw new InvalidOperationException("Startup opened a second listener.");
            using (var lease = roles.TryAcquire(CastRole.Sending) ?? throw new InvalidOperationException("Could not reserve sending."))
            {
                Phase("pausing receiver for outgoing role");
                await StopReceiverAsync();
                Render();
                if (ReadinessTitle.Text != L("Paused") || AddressList.Visibility != Visibility.Collapsed || receiver is not null)
                    throw new InvalidOperationException("Sending did not pause the actual listener and hide its endpoints.");
                if (roles.TryAcquire(CastRole.Receiving) is not null)
                    throw new InvalidOperationException("Receiving was admitted while sending.");
            }
            await StartReceiverAsync();
            Phase("checking receiver restart and discovery identity");
            if (receiver is null || ReadinessTitle.Text != L("Ready"))
                throw new InvalidOperationException("Receiving did not restart after the outgoing lease ended.");
            using var connection = new TcpClient();
            await connection.ConnectAsync(IPAddress.Loopback, receiver.Port);
            checks.Add("Outgoing role closes the listener; release restarts a responsive listener.");
            discovered = [retiredSelf, new(IPAddress.Loopback, receiver.Port, "Self", false, instanceId),
                new(IPAddress.Loopback, receiver.Port == 65535 ? 65534 : receiver.Port + 1, "Other", false, Guid.NewGuid().ToString("N"))];
            RenderDevices();
            if (ReceiverList.ItemsSource is not ReceiverRow[] devices || devices.Length != 1 || devices[0].Name != "Other")
                throw new InvalidOperationException("Discovery listed this app as its own target.");
            checks.Add("Nearby list excludes current/retired self identities but retains a different local app instance.");
            AppWindow.Resize(new Windows.Graphics.SizeInt32(760, 740));
            Phase("checking responsive layout");
            await Task.Delay(150);
            if (Grid.GetRow(ReceiveCard) != 1) throw new InvalidOperationException("Narrow layout did not stack the cards.");
            checks.Add("Narrow windows stack sending and receiving panels.");
            Phase("checking whole-home scrolling with and without a long error");
            using (var layoutTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
            {
                var layoutMeasurements = new List<JsonNode>();
                await CheckHomeLayoutAsync(layoutMeasurements, journal, layoutTimeout.Token);
                checks.Add($"Whole-home scrolling and Tab bring-into-view pass in {layoutMeasurements.Count} short-window layouts.");
            }
            SetSource(WindowsVideoSource.SelectDefaultDisplay());
            Phase("checking failed destination and worker retirement");
            using var unavailable = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            unavailable.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var unavailablePort = ((IPEndPoint)unavailable.LocalEndPoint!).Port;
            var beforeFailure = diagnostics.Count;
            await StartSendingAsync(new(IPAddress.Loopback, unavailablePort, "Unavailable test receiver", false));
            if (receiver is null || ReadinessTitle.Text != L("Ready") || !Problem.IsOpen || roles.Role != CastRole.Idle ||
                outgoing is not null || ReceiverList.ItemsSource is ReceiverRow[] failedRows && failedRows.Any(row => row.IsActive) ||
                !diagnostics.Skip(beforeFailure).Any(detail => detail.Contains("SocketException", StringComparison.Ordinal)))
                throw new InvalidOperationException("A real outgoing TCP connection failure did not report its error and restore receiving.");
            checks.Add("Capture source preflight followed by a real outgoing TCP failure reports the error and restores READY.");
            Phase("checking bind conflict and recovery");
            await StopReceiverAsync();
            var blocker = new TcpListener(IPAddress.Loopback, 0);
            blocker.Start();
            try
            {
                var blockedPort = ((IPEndPoint)blocker.LocalEndpoint).Port;
                await StartReceiverAsync(blockedPort);
                if (receiver is not null || receiverState.Phase != ReceiverUiPhase.Unavailable ||
                    ReadinessTitle.Text != L("ReceiverPhaseUnavailable") || !Problem.IsOpen || !CanSend ||
                    !Problem.Message.Contains($"TCP {blockedPort}", StringComparison.Ordinal))
                    throw new InvalidOperationException("A bound port did not retain an explicit unavailable state while leaving sending enabled.");
            }
            finally { blocker.Stop(); }
            await StartReceiverAsync();
            if (receiver is null || ReadinessTitle.Text != L("Ready"))
                throw new InvalidOperationException("Receiving did not recover after the conflicting listener was released.");
            checks.Add("Real bind conflict retains its startup error, leaves sending enabled, and recovers after the port is released.");
            Phase("checking sharing settings");
            checks.Add(await VerifySharingSettingsAsync(CancellationToken.None));
            var captureTargets = CaptureSource.Enumerate();
            if (!captureTargets.Any(target => !target.IsWindow) ||
                !captureTargets.Any(target => target.IsWindow && target.Handle == WinRT.Interop.WindowNative.GetWindowHandle(this)))
                throw new InvalidOperationException("The target-aware source selector did not enumerate displays and this window.");
            (source ?? throw new InvalidOperationException("Capture source was not selected.")).ReadColor().Validate();
            checks.Add("Target-aware capture enumerates displays/windows and preserves per-display HDR mode with explicit known/unknown luminance metadata.");
            Phase("checking inline send negotiation, capture and cleanup");
            await RunInlineSendingSelfTestAsync(checks);
            Phase("all checks completed");
        }
        catch (Exception error) { failure = $"{phase}: {error}"; Diagnostic($"UI self-test failed: {failure}"); }
        try
        {
            journal?.Write($"UI self-test phase: writing result; passed={failure is null}, checks={checks.Count}, lastPhase={phase}");
            File.WriteAllText(reportFile, JsonData.Text(JsonData.Object(
                ("passed", failure is null), ("checks", JsonData.Value(checks)), ("failure", failure), ("phase", phase),
                ("diagnosticLogPath", diagnosticLogPath), ("version", AppVersion.Current().Label), ("diagnostics", JsonData.Value(diagnostics))),
                indented: true));
        }
        finally { diagnosticLog = previousLog; diagnosticLogPath = previousLogPath; }
    }
}
