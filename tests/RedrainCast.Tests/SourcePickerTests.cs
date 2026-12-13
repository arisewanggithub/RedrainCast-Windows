using RedrainCast.Core;
using Xunit;

namespace RedrainCast.Tests;

public sealed class SourcePickerTests
{
    [Fact]
    public void ManualPickerRefreshChecksHintsWithoutReplacingTargetAndNearbyUsesSeparateSetup()
    {
        var main = Fixture("MainWindow.xaml");
        var manualStart = main.IndexOf("private async Task StartSendingAsync", StringComparison.Ordinal);
        var nearbyStart = main.IndexOf("private async Task StartNearbySendingAsync", manualStart, StringComparison.Ordinal);
        var manual = main[manualStart..nearbyStart];
        var pickerStart = manual.IndexOf("if (settings.EnableVideo && !HasCaptureSource)", StringComparison.Ordinal);
        var pickerEnd = manual.IndexOf("sending = SendAsync(endpoint)", pickerStart, StringComparison.Ordinal);
        var picker = manual[pickerStart..pickerEnd];
        Assert.Contains("await (chooseSource ?? PickSourceAsync)()", picker);
        Assert.Contains("sending is not null || !CanSend || settings.EnableVideo && !HasCaptureSource", picker);
        Assert.Contains("ManualDestinationCheck.RejectionKey(endpoint, discovered, IsSelf)", picker);
        Assert.Contains("ReportAction(new ArgumentException", picker);
        Assert.DoesNotContain("endpoint =", manual);
        Assert.DoesNotContain("ManualDestinationCheck", manual[..pickerStart]);
        Assert.Contains("endpoint.Busy || IsSelf(endpoint)", manual[..pickerStart]);

        var nearby = main[nearbyStart..main.IndexOf("private async Task SendAsync", nearbyStart, StringComparison.Ordinal)];
        Assert.Contains("new NearbyConnectionSetup(group, candidate, nearbyDirectory)", nearby);
        Assert.Contains("setup.ThrowIfUnavailable()", nearby);
        Assert.Contains("sending = SendAsync(endpoint, setup)", nearby);
        Assert.DoesNotContain("ManualDestinationCheck", nearby);
        var clickStart = main.IndexOf("private async void ManualConnect_Click", StringComparison.Ordinal);
        var click = main[clickStart..main.IndexOf("private void CopyAddress_Click", clickStart, StringComparison.Ordinal)];
        Assert.Contains("target = EndpointText.Parse(input.Text)", click);
        Assert.Contains("await StartSendingAsync(target)", click);
        var deviceStart = main.IndexOf("private async void DeviceAction_Click", StringComparison.Ordinal);
        var device = main[deviceStart..manualStart];
        Assert.Contains("else if (row.Group is { } group)", device);
        Assert.Contains("await StartNearbySendingAsync(group, candidate)", device);
    }

    private sealed record Source(string Name, SourceIdentity Identity);
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", name + ".cs.txt"));

    [Fact]
    public void GroupingPreservesEnumerationOrderAndDuplicateTitles()
    {
        Source[] sources = [
            new("same", new(4, true)), new("Display 1", new(1, false)),
            new("same", new(5, true)), new("Display 2", new(2, false))];
        Assert.Equal(new nint[] { 1, 2 }, SourcePickerPolicy.Group(sources, s => s.Identity.IsWindow, false).Select(s => s.Identity.Handle));
        Assert.Equal(new nint[] { 4, 5 }, SourcePickerPolicy.Group(sources, s => s.Identity.IsWindow, true).Select(s => s.Identity.Handle));
        Assert.NotEqual(sources[0].Identity, sources[2].Identity);
        Assert.NotEqual(new SourceIdentity(1, true), new SourceIdentity(1, false));
    }

    [Theory]
    [InlineData(false, false, CastRole.Idle, true)]
    [InlineData(true, false, CastRole.Idle, false)]
    [InlineData(false, true, CastRole.Idle, false)]
    [InlineData(false, false, CastRole.Receiving, false)]
    [InlineData(false, false, CastRole.Sending, false)]
    [InlineData(true, true, CastRole.Receiving, false)]
    public void SelectionRequiresAnUncancelledIdleLifetime(bool cancelled, bool closing, CastRole role, bool expected) =>
        Assert.Equal(expected, SourcePickerPolicy.CanSelect(cancelled, closing, role));

    [Fact]
    public void AudioOnlyDoesNotRequireOrOpenAVisualSourceAndCannotEnterFullscreen()
    {
        var main = Fixture("MainWindow.xaml");
        var gate = main[main.IndexOf("private bool CanSend", StringComparison.Ordinal)..
            main.IndexOf("private void RenderDevices()", StringComparison.Ordinal)];
        Assert.Contains("(settings.EnableVideo || settings.EnableAudio)", gate);
        Assert.Contains("private bool HasCaptureSource => source is not null && !source.Closed.IsCancellationRequested", gate);
        Assert.Contains("if (settings.EnableVideo && !HasCaptureSource)", main);
        Assert.Contains("await (chooseSource ?? PickSourceAsync)()", main);
        Assert.Contains("!CanSend || settings.EnableVideo && !HasCaptureSource", main);
        Assert.Contains("ChooseSource.IsEnabled = SettingsButton.IsEnabled && settings.EnableVideo;", main);
        Assert.Contains("roles.Role != CastRole.Idle || !settings.EnableVideo", main);
        Assert.Contains("var selected = selectedSettings.EnableVideo", main);
        Assert.Contains("await using var outgoingVideo = selected is null ? null :", main);
        Assert.Contains("video.IsPlaying && !video.IsAudioOnly", main);
        Assert.Contains("var playing = !video.IsAudioOnly &&", main);
        Assert.Contains("ReadinessTitle.Text = L(\"ReceivingAudio\")", main);
        Assert.Contains("ReadinessDetail.Text += \"\\n\" + L(\"StatisticsUnavailable\")", main);
        Assert.Contains("mode.SelectedIndex == 1 ? \"\\n\" + L(\"StatisticsUnavailable\")", main);
    }

    [Fact]
    public void AudioOnlyReceiverExposesLocalStopWithoutStoppingTheListener()
    {
        var main = Fixture("MainWindow.xaml");
        var xaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "MainWindow.xaml"));
        Assert.Contains("Click=\"StopIncomingAudio_Click\"", xaml);
        Assert.Contains("StopIncomingAudio.Content = L(\"Stop\")", main);
        Assert.Contains("StopIncomingAudio.Visibility = role == CastRole.Receiving && video.IsAudioOnly", main);
        var start = main.IndexOf("private async void StopIncomingAudio_Click", StringComparison.Ordinal);
        var handler = main[start..main.IndexOf("private async void ChooseSource_Click", start, StringComparison.Ordinal)];
        Assert.Contains("await current.DisconnectAsync()", handler);
        Assert.DoesNotContain("StopReceiverAsync", handler);
    }

    [Fact]
    public void PreviewBudgetIncludesOnlyVisibleAvailableSources()
    {
        var previews = SourcePickerPolicy.VisiblePreviews(Enumerable.Range(0, 40), n => n >= 10, n => n == 11);
        Assert.Equal(new[] { 10, 12, 13, 14, 15, 16 }, previews);
        Assert.Equal(SourcePickerPolicy.MaximumVisiblePreviews, previews.Length);
        Assert.Empty(SourcePickerPolicy.VisiblePreviews(Enumerable.Range(0, 40), _ => false, _ => false));
    }

    [Fact]
    public void PickerSelectionHasNoDropdownChooseSendOrPersistence()
    {
        var main = Fixture("MainWindow.xaml");
        var start = main.IndexOf("private async void ChooseSource_Click", StringComparison.Ordinal);
        var selection = main[start..main.IndexOf("private async void DeviceAction_Click", start, StringComparison.Ordinal)];
        Assert.DoesNotContain("ComboBox", selection);
        Assert.DoesNotContain("PrimaryButtonText", selection);
        Assert.DoesNotContain("StartSendingAsync", selection);
        Assert.DoesNotContain("SaveSettings", selection);
        Assert.Contains("await using var picker", selection);
        Assert.Contains("CaptureSource.Enumerate(owner)", selection);
        Assert.Contains("SourcePickerPolicy.CanSelect(cancelled.IsCancellationRequested, closing, roles.Role)", selection);
        var picker = Fixture("SourcePicker");
        Assert.DoesNotContain("PrimaryButtonText", picker);
        Assert.Contains("Dialog.CloseButtonText = strings.Get(\"Cancel\")", picker);
        Assert.Equal("Cancel", EnglishCatalog.Get("Cancel"));
        Assert.Contains("button.Click +=", picker);
        Assert.Contains("AutomationProperties.SetName", picker);
        Assert.Contains("Dialog.Hide()", picker);
    }

    [Fact]
    public void ClosedSourceFailsExplicitlyBeforeOpeningAndPickerRemainsAvailable()
    {
        var source = Fixture("CaptureSource");
        Assert.Contains("if (!CaptureSource.IsAvailable(this))", source);
        Assert.Contains("throw new IOException(\"This source closed", source);
        Assert.Contains("process == target.ProcessId", source);
        var picker = Fixture("SourcePicker");
        var select = picker[picker.IndexOf("private void Select", StringComparison.Ordinal)..picker.IndexOf("private bool Visible", StringComparison.Ordinal)];
        Assert.True(select.IndexOf("target.Open()", StringComparison.Ordinal) < select.IndexOf("Selected = selected", StringComparison.Ordinal));
        Assert.Equal(2, select.Split("!canSelect()", StringSplitOptions.None).Length - 1);
        Assert.Contains("errorKey = \"CannotSelectSource\"", select);
        Assert.StartsWith("Cannot select this source", EnglishCatalog.Get("CannotSelectSource"));
    }

    [Fact]
    public void PreviewStartupCleanupAndResourceBoundsAreWired()
    {
        var picker = Fixture("SourcePicker");
        Assert.Contains("Dialog.Opened +=", picker);
        Assert.Contains("previews = PreviewAsync()", picker);
        Assert.Contains("Dialog.Closing += (_, _) => stop.Cancel()", picker);
        Assert.Contains("scroll.ViewChanged += (_, _) => reading?.Cancel()", picker);
        Assert.Contains("SourcePickerPolicy.VisiblePreviews", picker);
        Assert.Contains("await previews", picker);
        Assert.Contains("tile.Image.Source = null", picker);
        Assert.Contains("using var bitmap = await capture.ReadAsync", picker);
        var thumbnail = Fixture("CaptureThumbnail");
        Assert.Contains("TimeSpan.FromSeconds(1)", thumbnail);
        Assert.Contains("using var pool", thumbnail);
        Assert.Contains("using var session", thumbnail);
        Assert.Contains("using var frame", thumbnail);
        Assert.Contains("Math.Min(320", thumbnail);
        Assert.DoesNotContain("ReadColor", thumbnail);
        Assert.DoesNotContain("Encoder", thumbnail);
        Assert.DoesNotContain("File.", thumbnail);
        Assert.DoesNotContain("RequestAccess", thumbnail);
        var main = Fixture("MainWindow.xaml");
        var startup = main[main.IndexOf("private async Task InitializeCoreAsync", StringComparison.Ordinal)..main.IndexOf("private void Diagnostic", StringComparison.Ordinal)];
        Assert.DoesNotContain("CaptureThumbnail", startup);
        Assert.DoesNotContain("SourcePicker", startup);
    }
}
