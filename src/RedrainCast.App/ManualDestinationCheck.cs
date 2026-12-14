using System.Net;
using RedrainCast.Send.Core;

namespace RedrainCast.App;

internal static class ManualDestinationCheck
{
    internal static bool IsLocalAddress(IPAddress address, IEnumerable<IPAddress> localAddresses) =>
        localAddresses.Any(local => MatchesAddressForRejection(address, local));

    // Missing link-local scope broadens rejection hints, never identity or routing.
    private static bool MatchesAddressForRejection(IPAddress address, IPAddress observed) =>
        observed.Equals(address) ||
        address.IsIPv6LinkLocal && address.ScopeId == 0 && observed.IsIPv6LinkLocal &&
        address.GetAddressBytes().AsSpan().SequenceEqual(observed.GetAddressBytes());

    internal static string? RejectionKey(ReceiverEndpoint endpoint, IEnumerable<ReceiverEndpoint> discovered,
        Func<ReceiverEndpoint, bool> isSelf)
    {
        var matching = discovered.Where(item =>
            item.Port == endpoint.Port && MatchesAddressForRejection(endpoint.Address, item.Address)).ToArray();
        if (endpoint.Busy || matching.Any(item => item.Busy)) return "ReceiverBusy";
        return isSelf(endpoint) || matching.Any(isSelf) ? "ChooseOtherDevice" : null;
    }
}
