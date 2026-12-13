using RedrainCast.Send.Core;

namespace RedrainCast.App;

internal static class ManualDestinationCheck
{
    internal static string? RejectionKey(ReceiverEndpoint endpoint, IEnumerable<ReceiverEndpoint> discovered,
        Func<ReceiverEndpoint, bool> isSelf)
    {
        var matching = discovered.Where(item =>
            item.Address.Equals(endpoint.Address) && item.Port == endpoint.Port).ToArray();
        if (endpoint.Busy || matching.Any(item => item.Busy)) return "ReceiverBusy";
        return isSelf(endpoint) || matching.Any(isSelf) ? "ChooseOtherDevice" : null;
    }
}
