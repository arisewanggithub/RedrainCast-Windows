using RedrainCast.Send.Core;
using System.Xml.Linq;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class WindowSizingTests
{
    [Theory]
    [InlineData(96, 16, 39, 916, 839, 656, 519)]
    [InlineData(120, 20, 50, 1145, 1050, 820, 650)]
    [InlineData(144, 24, 58, 1374, 1258, 984, 778)]
    [InlineData(192, 32, 78, 1832, 1678, 1312, 1038)]
    public void LogicalLaunchAndMinimumSizesScaleToPhysicalPixels(uint dpi, int frameWidth, int frameHeight,
        int width, int height, int minimumWidth, int minimumHeight)
    {
        var placement = WindowSizingPolicy.Create(dpi, 0, 0, 4000, 3000, frameWidth, frameHeight);
        Assert.Equal(width, placement.Width);
        Assert.Equal(height, placement.Height);
        Assert.Equal(minimumWidth, placement.MinimumWidth);
        Assert.Equal(minimumHeight, placement.MinimumHeight);
        Assert.Equal((4000 - width) / 2, placement.X);
        Assert.Equal((3000 - height) / 2, placement.Y);
    }

    [Theory]
    [InlineData(96, 1024, 768)]
    [InlineData(144, 1920, 1080)]
    [InlineData(192, 1024, 768)]
    [InlineData(288, 1920, 1080)]
    [InlineData(384, 1280, 720)]
    public void HighDpiAndSmallWorkAreasNeverForceAnOversizedMinimum(uint dpi, int workWidth, int workHeight)
    {
        var placement = WindowSizingPolicy.Create(dpi, -workWidth, 60, workWidth, workHeight, 32, 78);
        Assert.InRange(placement.Width, 1, (int)(workWidth * 0.9));
        Assert.InRange(placement.Height, 1, (int)(workHeight * 0.9));
        Assert.InRange(placement.MinimumWidth, 1, placement.Width);
        Assert.InRange(placement.MinimumHeight, 1, placement.Height);
        Assert.True(placement.X >= -workWidth && placement.X + placement.Width <= 0);
        Assert.True(placement.Y >= 60 && placement.Y + placement.Height <= 60 + workHeight);
    }

    [Fact]
    public void InvalidMonitorMetricsAreReportedRatherThanSilentlyDefaulted()
    {
        Assert.Throws<ArgumentException>(() => WindowSizingPolicy.Create(0, 0, 0, 1920, 1080, 0, 0));
        Assert.Throws<ArgumentException>(() => WindowSizingPolicy.Create(96, 0, 0, 0, 1080, 0, 0));
        Assert.Throws<ArgumentException>(() => WindowSizingPolicy.Create(96, 0, 0, 1920, 1080, -1, 0));
    }

    [Fact]
    public void PathologicalScalingAndTinyWorkAreasStillProduceUsablePositiveBounds()
    {
        var tiny = WindowSizingPolicy.Create(uint.MaxValue, 0, 0, 1, 1, 99, 99);
        Assert.Equal(new WindowPlacement(0, 0, 1, 1, 1, 1), tiny);
    }

    [Fact]
    public void SessionControlsAndDetailsLiveOnlyInTheReceiverRow()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "MainWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => document.Descendants().Single(element => (string?)element.Attribute(x + "Name") == name);
        Assert.DoesNotContain(document.Descendants(), element => element.Attribute(x + "Name")?.Value is
            "SendingBanner" or "StopSharing" or "SendingStatus" or "EncoderStatus");
        var receivers = Named("ReceiverList");
        var action = Assert.Single(receivers.Descendants(), element => element.Attribute("Click")?.Value == "DeviceAction_Click");
        Assert.Contains(action.Descendants(), element => element.Attribute("Text")?.Value == "{x:Bind ActionLabel, Mode=OneWay}");
        Assert.Equal("{x:Bind CanAct, Mode=OneWay}", action.Attribute("IsEnabled")?.Value);
        foreach (var property in new[] { "Status", "Parameters", "Encoder" })
            Assert.Contains(receivers.Descendants(), element => element.Attribute("Text")?.Value == $"{{x:Bind {property}, Mode=OneWay}}");
    }

    [Fact]
    public void NearbySelectorAndConfirmedTextAreExclusiveWithBoundedWrappingPopup()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "MainWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var receivers = document.Descendants().Single(element => element.Attribute(x + "Name")?.Value == "ReceiverList");
        var selector = Assert.Single(receivers.Descendants(), element => element.Name.LocalName == "ComboBox");
        Assert.Equal("240", selector.Attribute("MaxDropDownHeight")?.Value);
        Assert.Equal("{x:Bind SelectedAddress, Mode=TwoWay}", selector.Attribute("SelectedItem")?.Value);
        Assert.Equal("{x:Bind local:MainWindow.CardVisibility(ShowAddressSelector), Mode=OneWay}", selector.Attribute("Visibility")?.Value);
        var address = Assert.Single(receivers.Descendants(), element => element.Attribute("Text")?.Value == "{x:Bind DisplayAddress, Mode=OneWay}");
        Assert.Equal("{x:Bind local:MainWindow.CardVisibility(ShowAddressText), Mode=OneWay}", address.Attribute("Visibility")?.Value);
        Assert.All(receivers.Descendants().Where(element => element.Name.LocalName == "TextBlock"),
            element => Assert.Equal("Wrap", element.Attribute("TextWrapping")?.Value));
    }

    [Fact]
    public void NearbyCardKeepsStatusInHeaderAndIdentityOnlyInAccessibility()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "MainWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var receivers = document.Descendants().Single(element => element.Attribute(x + "Name")?.Value == "ReceiverList");
        var name = Assert.Single(receivers.Descendants(), element => element.Attribute("Text")?.Value == "{x:Bind Name, Mode=OneWay}");
        var status = Assert.Single(receivers.Descendants(), element => element.Attribute("Text")?.Value == "{x:Bind Status, Mode=OneWay}");
        Assert.Same(name.Parent, status.Parent);
        Assert.Equal("1", status.Attribute("Grid.Column")?.Value);
        Assert.Equal("Right", status.Attribute("TextAlignment")?.Value);
        Assert.Equal("Polite", status.Attribute("AutomationProperties.LiveSetting")?.Value);
        Assert.DoesNotContain(receivers.Descendants(), element => element.Attribute("Text")?.Value == "{x:Bind IdentityLabel, Mode=OneWay}");
        foreach (var element in new[] { name }.Concat(receivers.Descendants().Where(element =>
                     element.Name.LocalName == "ComboBox" || element.Attribute("Click")?.Value == "DeviceAction_Click")))
            Assert.Equal("{x:Bind IdentityLabel, Mode=OneWay}", element.Attribute("AutomationProperties.HelpText")?.Value);
    }

    [Fact]
    public void NearbyAddressUsesAvailableWidthAndAnchorsActionWithoutTrimmingChoices()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "MainWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var receivers = document.Descendants().Single(element => element.Attribute(x + "Name")?.Value == "ReceiverList");
        var selector = Assert.Single(receivers.Descendants(), element => element.Name.LocalName == "ComboBox");
        var action = Assert.Single(receivers.Descendants(), element => element.Attribute("Click")?.Value == "DeviceAction_Click");
        var address = Assert.Single(receivers.Descendants(), element => element.Attribute("Text")?.Value == "{x:Bind DisplayAddress, Mode=OneWay}");
        Assert.Same(selector.Parent, action.Parent);
        Assert.Same(selector.Parent, address.Parent);
        Assert.Equal("1", action.Attribute("Grid.Column")?.Value);
        Assert.All(new[] { selector, action, address },
            element => Assert.Equal("Center", element.Attribute("VerticalAlignment")?.Value));
        var row = selector.Parent!;
        Assert.Equal("Stretch", row.Attribute("HorizontalAlignment")?.Value);
        Assert.Null(row.Attribute("MaxWidth"));
        Assert.Null(row.Attribute("Width"));
        Assert.Null(selector.Attribute("Width"));
        Assert.Equal("0", selector.Attribute("MinWidth")?.Value);
        Assert.Equal("*", row.Elements().Single(element => element.Name.LocalName == "Grid.ColumnDefinitions")
            .Elements().First().Attribute("Width")?.Value);
        Assert.Equal("Auto", row.Elements().Single(element => element.Name.LocalName == "Grid.ColumnDefinitions")
            .Elements().Last().Attribute("Width")?.Value);
        var label = Assert.Single(selector.Descendants(), element => element.Name.LocalName == "TextBlock");
        Assert.Equal("{x:Bind Label}", label.Attribute("Text")?.Value);
        Assert.Equal("Wrap", label.Attribute("TextWrapping")?.Value);
        Assert.Null(label.Attribute("MaxWidth"));
        Assert.Null(label.Attribute("MaxLines"));
        Assert.Null(label.Attribute("TextTrimming"));
    }
}
