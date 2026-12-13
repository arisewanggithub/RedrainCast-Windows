using System.Net;
using System.Globalization;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public sealed record ReceiverEndpoint(IPAddress Address, int Port, string Name, bool Busy, string? InstanceId = null,
    HdrReceiverCapabilities? Capabilities = null, string? NetworkKey = null, string? InterfaceName = null)
{
    public HdrReceiverCapabilities HdrCapabilities => Capabilities ?? HdrReceiverCapabilities.None;
    public string Key => $"{Address}:{Port}";
    public override string ToString() => $"{Name} - {Address} : {Port}{(Busy ? " (busy)" : "")}";

    public static ReceiverEndpoint Manual(string address, int port)
    {
        var input = ManualReceiverInput.Parse(address, port.ToString(CultureInfo.InvariantCulture));
        return input.Endpoint ?? throw new ArgumentException(string.Join(" ",
            new[] { input.AddressError, input.PortError }.OfType<string>()));
    }
}

public sealed record ManualReceiverInput(ReceiverEndpoint? Endpoint, string? AddressError, string? PortError)
{
    public static ManualReceiverInput Parse(string address, string port)
    {
        string? addressError = null, portError = null;
        if (string.IsNullOrWhiteSpace(address)) addressError = "Enter the receiver's IP address.";
        else if (!IPAddress.TryParse(address.Trim(), out _)) addressError = "Enter a numeric IPv4 or IPv6 address.";
        if (!int.TryParse(port.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var portNumber) ||
            portNumber is < 1 or > 65535)
            portError = "Enter a whole-number TCP port from 1 to 65535.";
        var endpoint = addressError == null && portError == null
            ? new ReceiverEndpoint(IPAddress.Parse(address.Trim()), portNumber, "Manual receiver", false) : null;
        return new(endpoint, addressError, portError);
    }

    public (string? Address, string? Port) Feedback(bool addressTouched, bool portTouched) =>
        (addressTouched ? AddressError : null, portTouched ? PortError : null);
}

public sealed record ReceiverChoice(ReceiverEndpoint? Endpoint, bool IsCurrent = true)
{
    public static ReceiverChoice Manual { get; } = new(Endpoint: null);
    public bool IsManual => Endpoint == null;
    public override string ToString() => IsManual ? "Manually specify..." :
        $"{Endpoint}{(IsCurrent ? "" : " (unavailable)")}";
}

public sealed class ReceiverSelection
{
    public IReadOnlyList<ReceiverChoice> Choices { get; private set; } = [ReceiverChoice.Manual];
    public ReceiverChoice? Selected { get; private set; }
    private bool canAutoSelect = true;

    public void Refresh(IReadOnlyList<ReceiverEndpoint> endpoints)
    {
        var choices = endpoints.Select(endpoint => new ReceiverChoice(endpoint)).ToList();
        if (Selected is { IsManual: false } previous)
        {
            var current = choices.FirstOrDefault(choice => choice.Endpoint!.Key == previous.Endpoint!.Key);
            if (current == null)
            {
                current = previous with { IsCurrent = false };
                choices.Add(current);
            }
            Selected = current;
        }
        choices.Add(ReceiverChoice.Manual);
        Choices = choices;
        if (Selected == null && canAutoSelect)
        {
            Selected = choices.FirstOrDefault(choice => choice.Endpoint is { Busy: false } && choice.IsCurrent);
            if (Selected != null) canAutoSelect = false;
        }
    }

    public void Select(ReceiverChoice choice)
    {
        if (!Choices.Contains(choice)) throw new ArgumentException("Choose a receiver from the current list.");
        Selected = choice;
        canAutoSelect = false;
    }

    public ReceiverEndpoint Resolve(string manualAddress, string manualPort)
    {
        var choice = Selected ?? throw new ArgumentException("Select a receiver or choose Manually specify.");
        if (choice.IsManual)
        {
            var input = ManualReceiverInput.Parse(manualAddress, manualPort);
            return input.Endpoint ?? throw new ArgumentException(string.Join(" ",
                new[] { input.AddressError, input.PortError }.OfType<string>()));
        }
        if (!choice.IsCurrent) throw new ArgumentException("The selected receiver is no longer advertised. Select another receiver or use manual entry.");
        var endpoint = choice.Endpoint!;
        if (endpoint.Busy) throw new ArgumentException("The selected receiver is busy. Its active cast will not be evicted.");
        return endpoint;
    }
}

public sealed class DiscoveryTable
{
    private readonly ReceiverDirectory directory;

    public DiscoveryTable(TimeProvider? timeProvider = null) => directory = new(timeProvider: timeProvider);

    public bool Observe(ReadOnlySpan<byte> payload, IPAddress source, DateTimeOffset now,
        string? networkKey = null, string? interfaceName = null) =>
        directory.Observe(payload, source, new(networkKey ?? "legacy", 0, interfaceName ?? ""), now);

    public IReadOnlyList<ReceiverEndpoint> Snapshot(DateTimeOffset now) =>
        directory.Snapshot(now).SelectMany(group => group.Endpoints.Select(candidate => candidate.Endpoint))
            .OrderBy(endpoint => endpoint.Key, StringComparer.Ordinal).ToArray();
}
