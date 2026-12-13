using System.Net;
using System.Text.Json;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class EndpointDisplayTests
{
    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1 : 27184")]
    [InlineData("192.0.2.1", "192.0.2.1 : 27184")]
    [InlineData("::1", "[::1] : 27184")]
    public void DisplayUsesSpacesWithoutChangingAddresses(string address, string expected) =>
        Assert.Equal(expected, Discovery.DisplayEndpoint(IPAddress.Parse(address), 27184));

    [Fact]
    public void AdvertisementKeepsANumericPort()
    {
        using var document = JsonDocument.Parse(Discovery.Advertisement("Test", 27184, false,
            Guid.NewGuid().ToString("N"), addresses: [IPAddress.Parse("192.0.2.1")]));
        Assert.Equal(JsonValueKind.Number, document.RootElement.GetProperty("port").ValueKind);
        Assert.Equal(27184, document.RootElement.GetProperty("port").GetInt32());
    }

    [Fact]
    public void AdvertisementUsesTheFullDisplaySelectionWithBusyIdentityAndCapabilities()
    {
        var selected = ReceiverAddresses.SelectAddresses(new[]
        {
            new ReceiverAddress(IPAddress.Parse("192.0.2.2"), "Ethernet"),
            new ReceiverAddress(IPAddress.Parse("fd00::2"), "Ethernet"),
            new ReceiverAddress(IPAddress.Parse("2001:db8::2"), "Wi-Fi"),
            new ReceiverAddress(IPAddress.Parse("fe80::2%4"), "Wi-Fi")
        });
        var identity = Guid.NewGuid().ToString("N");
        var capabilities = new RedrainCast.Protocol.HdrReceiverCapabilities(true, true, true);
        using var document = JsonDocument.Parse(Discovery.Advertisement("Test", 54322, true, identity,
            capabilities, selected.Select(item => item.Address).ToArray()));
        var json = document.RootElement;
        Assert.Equal(selected.Select(item => item.Address.ToString()),
            json.GetProperty("addresses").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(identity, json.GetProperty("instanceId").GetString());
        Assert.Equal("busy", json.GetProperty("state").GetString());
        Assert.Equal(54322, json.GetProperty("port").GetInt32());
        Assert.Equal(capabilities, RedrainCast.Protocol.HdrVideoProtocol.Capabilities(json));
    }

    [Fact]
    public void OversizedSnapshotsFailExplicitlyWithoutTruncation()
    {
        var addresses = Enumerable.Range(1, 17).Select(index => IPAddress.Parse($"192.0.2.{index}")).ToArray();
        Assert.Contains("16 addresses", Assert.Throws<ArgumentException>(() =>
            Discovery.Advertisement("Test", 54321, false, Guid.NewGuid().ToString("N"), addresses: addresses)).Message);
        var longAddresses = Enumerable.Range(1, 16)
            .Select(index => IPAddress.Parse($"2001:db8:ffff:ffff:ffff:ffff:ffff:{index:x}")).ToArray();
        Assert.Contains("1024 bytes", Assert.Throws<ArgumentException>(() =>
            Discovery.Advertisement(new string('n', 80), 54321, false, Guid.NewGuid().ToString("N"),
                new(true, true, true), longAddresses)).Message);
        Assert.Contains("excluded", Assert.Throws<ArgumentException>(() =>
            Discovery.Advertisement("Test", 54321, false, Guid.NewGuid().ToString("N"),
                addresses: [IPAddress.Parse("fe80::1")])).Message);
    }
}
