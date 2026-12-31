using Xunit;
using RedrainCast.Core;
using RedrainCast.App;

namespace RedrainCast.Tests;

public sealed class ReleaseUiCopyTests
{
    private static string WindowSource => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "fixtures", "MainWindow.xaml.cs.txt"));

    [Fact]
    public void SelectedTimingNegotiationUsesLocalizedUnavailableActionRatherThanNetworkHelp()
    {
        Assert.Contains("VideoSyncNegotiationException.Contains(error) ? \"SyncVideoToAudioUnavailable\"", WindowSource);
        Assert.Contains("Turn off Sync video to audio", EnglishCatalog.Get("SyncVideoToAudioUnavailable"));
    }

    [Fact]
    public void ConnectionHelpCoversCompatiblePlatformsAndPublicSupport()
    {
        var source = WindowSource;
        var start = source.IndexOf("private async void Help_Click", StringComparison.Ordinal);
        var end = source.IndexOf("private void Root_KeyDown", start, StringComparison.Ordinal);
        var help = source[start..end];

        Assert.Contains("L(\"HelpBody\")", help);
        Assert.Contains("compatible Android devices", EnglishCatalog.Get("HelpBody"));
        Assert.DoesNotContain("both PCs", help);
        Assert.DoesNotContain("UDP 27183", help);
        Assert.Contains("https://redraincast.redrain.ccwu.cc/support/", help);
        Assert.Contains("https://redraincast.redrain.ccwu.cc/privacy/", help);
        Assert.Contains("new ScrollViewer", help);
        Assert.DoesNotContain("Diagnostic logs", help);
        Assert.DoesNotContain("DiagnosticDirectory", help);
        Assert.DoesNotContain("new Expander", help);
        Assert.Contains("not authenticated or encrypted", EnglishCatalog.Get("HelpBody"));
    }

    [Fact]
    public void FooterAndSelfTestUseTheSameDynamicReleaseLabel()
    {
        var source = WindowSource;
        Assert.Contains("VersionText.Text = L(\"Version\", AppVersion.Current().Label)", source);
        Assert.Equal("RedrainCast · {0}", EnglishCatalog.Get("Version"));
        Assert.Contains("var displayedVersion = L(\"Version\", AppVersion.Current().Label)", source);
        Assert.DoesNotContain("RedrainCast Preview", source);
    }

    [Theory]
    [InlineData("2026-12-04T11:54:46", "2026-12-04_11-54-46")]
    [InlineData("2026-07-04T00:01:02", "2026-07-04_00-01-02")]
    public void DebugLabelPreservesBuildLocalTime(string timestamp, string displayedTime)
    {
        Assert.Equal($"v0.1.20-Debug-{displayedTime}", AppBuildLabel.Debug("v0.1.20", timestamp));
    }

    [Fact]
    public void DebugLabelRejectsInvalidBuildTimestamp()
    {
        Assert.Throws<FormatException>(() => AppBuildLabel.Debug("v0.1.20", "not-a-timestamp"));
    }

    [Fact]
    public void SendingSelfTestUsesLocalizedRowStatuses()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "SendingSelfTest.cs.txt"));
        Assert.Contains("rows[1].Status != L(\"Busy\")", source);
        Assert.Contains("stopping[0].Status != L(\"Stopping\")", source);
        Assert.DoesNotContain("Status != \"Busy\"", source);
        Assert.DoesNotContain("Status != \"Stopping...\"", source);
    }
}
