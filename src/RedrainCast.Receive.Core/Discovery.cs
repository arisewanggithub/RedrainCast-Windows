using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;

namespace RedrainCast.Receive.Core;

public sealed record ListenerAddress(IPAddress Address, IPAddress? Broadcast = null, string AdapterName = "", int InterfaceIndex = 0);

public static class Discovery
{
    public const int Port = 27183;
    public const int MaximumAddresses = 16;
    public const int MaximumPayloadBytes = 1024;
    public static readonly IPAddress Ipv4MulticastAddress = IPAddress.Parse("239.255.83.67");
    public static readonly IPAddress Ipv6MulticastAddress = IPAddress.Parse("ff12::d343:5243");
    internal static TimeSpan NextOfferInterval(Random random) =>
        TimeSpan.FromMilliseconds(random.Next(1800, 2201));

    public static string DisplayEndpoint(IPAddress address, int port)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        var host = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
        return $"{host} : {port}";
    }

    public static IReadOnlyList<ListenerAddress> Addresses() =>
        ReceiverAddresses.OfferSources(ReceiverAddresses.Capture().Addresses, IPAddress.IPv6Any, true);

    public static byte[] Advertisement(string name, int port, bool busy, string? instanceId = null,
        HdrReceiverCapabilities? capabilities = null, IReadOnlyList<IPAddress>? addresses = null)
    {
        var fields = JsonData.Object(
            ("protocol", "screencopy"), ("version", Wire.Version), ("name", name),
            ("port", port), ("state", busy ? "busy" : "available"));
        if (instanceId is not null) fields["instanceId"] = instanceId;
        if (capabilities is { Hdr10: true }) fields["receiveCapabilities"] = capabilities.WireValue;
        var selected = addresses ?? ReceiverAddresses.Capture().Addresses.Select(item => item.Address).ToArray();
        if (selected.Count > MaximumAddresses)
            throw new ArgumentException("Discovery snapshot exceeds 16 addresses; automatic offers are disabled.");
        var eligible = ReceiverAddresses.SelectAdvertisementAddresses(selected.Select(address => new ReceiverAddress(address, "")));
        if (eligible.Count != selected.Distinct().Count())
            throw new ArgumentException("Discovery address list contains an excluded address.");
        fields["addresses"] = new JsonArray(eligible.Select(item =>
        {
            var literal = new IPAddress(item.Address.GetAddressBytes()).ToString();
            return (JsonNode)JsonValue.Create(literal)!;
        }).ToArray());
        var bytes = JsonData.Bytes(fields);
        if (bytes.Length > MaximumPayloadBytes)
            throw new ArgumentException("Discovery payload exceeds 1024 bytes; automatic offers are disabled.");
        return bytes;
    }
}
