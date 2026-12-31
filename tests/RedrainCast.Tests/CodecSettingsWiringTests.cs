using Xunit;

namespace RedrainCast.Tests;

public sealed class CodecSettingsWiringTests
{
    [Fact]
    public void OutgoingSessionUsesTheSameHevcLabelAsThePicker() =>
        Assert.Contains("\"h265\" => \"H.265 (HEVC)\"", Source);

    private static string Source => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "fixtures", "MainWindow.xaml.cs.txt"));

    [Fact]
    public void OpeningAndCancelDoNotPersistOrFallbackAndSaveUsesTypedChoice()
    {
        var source = Source;
        var start = source.IndexOf("private async Task ShowSharingSettingsAsync()", StringComparison.Ordinal);
        var save = source.IndexOf("dialog.PrimaryButtonClick +=", start, StringComparison.Ordinal);
        var dialog = source[start..save];
        Assert.Contains("ItemsSource = codecSelection?.Choices", dialog);
        Assert.Contains("SelectedItem = codecSelection?.Find(settings.VideoCodec)", dialog);
        Assert.Contains("codecSelection.SavedSelectionMessage(settings.VideoCodec)", dialog);
        Assert.Contains("dialog.CloseButtonClick += (_, _) => cancelled = true", dialog);
        Assert.DoesNotContain("File.Write", dialog);
        Assert.DoesNotContain("settings =", dialog);
        Assert.DoesNotContain("codec.SelectedIndex", source[start..]);
        Assert.Contains("ShowSharingSettingsDialogAsync(codecSelection, ReadCodecSelectionAsync)", dialog);
        var refresh = source.IndexOf("codecSelection = await refreshSelection();", save, StringComparison.Ordinal);
        var cancel = source.IndexOf("if (cancelled)", refresh, StringComparison.Ordinal);
        var validate = source.IndexOf("codecSelection.ValidateSelection(requested)", cancel, StringComparison.Ordinal);
        var write = source.IndexOf("File.WriteAllText(SettingsPath", validate, StringComparison.Ordinal);
        var move = source.IndexOf("File.Move(SettingsPath", write, StringComparison.Ordinal);
        var update = source.IndexOf("settings = next;", move, StringComparison.Ordinal);
        Assert.True(refresh > save && cancel > refresh && validate > cancel && write > validate && move > write && update > move);
        Assert.Contains("codec.SelectedItem as CodecChoice", source[save..validate]);
        Assert.Contains("click.Cancel = true;", source[cancel..validate]);
        Assert.Contains("error is ArgumentException ? \"SettingsValidation\" : \"RetryAction\";", source[update..]);
        Assert.Contains("RefreshSettingsLabels();", source[update..]);
        Assert.Contains("ReportAction(error, settingsErrorKey!, 0.1m.ToString(editCulture));", source[update..]);
    }

    [Fact]
    public void AudioOnlySkipsVideoMetadataAndRetainsVideoPreferencesWhileSavingQueueSelection()
    {
        var source = Source;
        var start = source.IndexOf("private async Task ShowSharingSettingsAsync()", StringComparison.Ordinal);
        var dialog = source[start..source.IndexOf("private void LoadSettings()", start, StringComparison.Ordinal)];
        Assert.Contains("if (settings.EnableVideo)", dialog);
        Assert.Contains("catch (Exception error) { ReportAction(error, \"SettingsUnavailable\"); }", dialog);
        var save = dialog[dialog.IndexOf("dialog.PrimaryButtonClick +=", StringComparison.Ordinal)..];
        Assert.Contains("if (videoEnabled)", save);
        Assert.Contains("next = settings with { EnableVideo = false, EnableAudio = true", save);
        Assert.Contains("VideoQueueLimitMs = videoEnabled ?", save);
        Assert.Contains(": settings.VideoQueueLimitMs", save);
        Assert.Contains("AudioQueueLimitMs = audioEnabled ?", save);
        Assert.Contains(": settings.AudioQueueLimitMs", save);
        Assert.Contains("next.Validate();", save);
        Assert.Contains("RefreshSourceLabel();", save);
        Assert.Contains("Render();", save);
    }

    [Fact]
    public void AudioChoicesAreGroupedHiddenWithTheirTrackAndPersistedWithoutResettingDisabledPreferences()
    {
        var source = Source;
        var start = source.IndexOf("private async Task ShowSharingSettingsDialogAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("private void LoadSettings()", start, StringComparison.Ordinal);
        var dialog = source[start..end];
        Assert.Contains("Tag = \"opus\", Content = \"Opus\"", dialog);
        Assert.Contains("Tag = \"aac\", Content = \"AAC\"", dialog);
        Assert.Contains("SelectedValue = settings.AudioCodec", dialog);
        Assert.Contains("settings.AudioCodec == \"raw\" && settings.AudioBitrate is < 16_000 or > 512_000", dialog);
        Assert.Contains("Tag = \"raw\", Content = \"PCM\"", dialog);
        Assert.DoesNotContain("if (settings.AudioCodec == \"raw\")", dialog);
        Assert.Contains("audioBitrate.Visibility = audioCodec.SelectedValue is \"raw\" ? Visibility.Collapsed : Visibility.Visible", dialog);
        Assert.Contains("videoGroup.Children.Add(element)", dialog);
        Assert.Contains("audioGroup.Children.Add(element)", dialog);
        Assert.Contains("videoGroup.Visibility = videoEnabled ? Visibility.Visible : Visibility.Collapsed", dialog);
        Assert.Contains("audioGroup.Visibility = audioEnabled ? Visibility.Visible : Visibility.Collapsed", dialog);
        Assert.Contains("var selectedAudioCodec = settings.AudioCodec;", dialog);
        Assert.Contains("var selectedAudioBitrate = settings.AudioBitrate;", dialog);
        Assert.Contains("if (audioEnabled)", dialog);
        Assert.Contains("CaptureSettings.TryParseAudioBitrate(audioBitrate.Text, editCulture, out var compressedBitrate)", dialog);
        Assert.Contains("selectedAudioBitrate = compressedBitrate;", dialog);
        Assert.Contains("selected != \"raw\" || settings.AudioCodec != \"raw\" || audioBitrate.Text != initialAudioBitrateText", dialog);
        Assert.Contains("throw new UiActionException(\"AudioSettingsValidation\")", dialog);
        Assert.Contains("AudioCodec = selectedAudioCodec, AudioBitrate = selectedAudioBitrate", dialog);
        Assert.Contains("new WindowsAudioSource(selectedSettings.AudioCodec, selectedSettings.AudioBitrate)", source);
        var labels = dialog[dialog.IndexOf("void RefreshSettingsLabels()", StringComparison.Ordinal)..
            dialog.IndexOf("remoteLive.Checked +=", StringComparison.Ordinal)];
        Assert.DoesNotContain("audioBitrate.Text =", labels);
        Assert.DoesNotContain("audioCodec.SelectedValue =", labels);
    }

    [Fact]
    public void MetadataUsesTheCaptureDeviceAndSelectedSourceWithoutActivationOrFallback()
    {
        var source = Source;
        var start = source.IndexOf("private async Task<CodecSelection> ReadCodecSelectionAsync()", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task ShowSharingSettingsAsync()", start, StringComparison.Ordinal);
        var metadata = source[start..end];
        Assert.Contains("var selectedSource = source;", metadata);
        Assert.Contains("WindowsVideoSource.ReadCaptureAdapterVendorId()", metadata);
        Assert.Contains("selectedSource?.ReadColor(Diagnostic).Hdr", metadata);
        Assert.Contains("throw new IOException(", metadata);
        Assert.Contains("ReferenceEquals(selectedSource, source)", metadata);
        Assert.DoesNotContain("?? false", metadata);
        Assert.DoesNotContain("?? 0", metadata);
        var media = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "WindowsVideoSource.cs.txt"));
        start = media.IndexOf("public static uint ReadCaptureAdapterVendorId()", StringComparison.Ordinal);
        end = media.IndexOf("private readonly CaptureSource source;", start, StringComparison.Ordinal);
        var adapter = media[start..end];
        Assert.Contains("public static uint ReadCaptureAdapterVendorId() => ReadCaptureAdapterIdentity().VendorId;", adapter);
        Assert.Contains("public static (uint VendorId, uint DeviceId) ReadCaptureAdapterIdentity()", adapter);
        Assert.Contains("using var device = CreateHardwareDevice();", adapter);
        Assert.Contains("using var dxgi = device.QueryInterface<IDXGIDevice>();", adapter);
        Assert.Contains("using var adapter = dxgi.GetAdapter();", adapter);
        Assert.Contains("return (adapter.Description.VendorId, adapter.Description.DeviceId);", adapter);
        Assert.DoesNotContain("HardwareEncoder", adapter);
        Assert.DoesNotContain("StartCapture", adapter);
        Assert.DoesNotContain("catch", adapter);
    }

    [Fact]
    public void SettingsAsyncVoidReportsFailuresIncludingInitialMetadataRead()
    {
        var source = Source;
        var start = source.IndexOf("private async void Settings_Click(", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task<CodecSelection>", start, StringComparison.Ordinal);
        Assert.Contains("try { await ShowSharingSettingsAsync(); }", source[start..end]);
        Assert.Contains("catch (Exception error) { ReportAction(error, \"SettingsUnavailable\"); }", source[start..end]);
    }
}
