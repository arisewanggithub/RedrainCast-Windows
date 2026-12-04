using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

/// <summary>Unicast query validation only. A hint must never be used as consent or authentication.</summary>
public static class LiveDiagnosticDiscovery
{
    public const int Port = 27184;
    public const int PacketBytes = 256;
    public const string Protocol = "redraincast-diagnostics";

    public static byte[]? Reply(ReadOnlySpan<byte> request, IPAddress source, IPAddress binding,
        int tcpPort, bool runtimeReady)
    {
        if (!runtimeReady || tcpPort is < 1 or > 65535 || request.Length != PacketBytes ||
            request.IndexOfAny((byte)'\r', (byte)'\n', (byte)'\t') >= 0 ||
            binding.AddressFamily != AddressFamily.InterNetwork || !IPAddress.IsLoopback(binding) ||
            source.AddressFamily != AddressFamily.InterNetwork || !IPAddress.IsLoopback(source)) return null;
        JsonElement value;
        try
        {
            value = LiveDiagnosticControlJson.Parse(request, PacketBytes, 2);
            LiveDiagnosticValidation.Fields(value, "protocol", "version", "nonce");
            if (LiveDiagnosticValidation.Text(value, "protocol") != Protocol ||
                !value.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                version.GetRawText() != "1") return null;
            var nonce = LiveDiagnosticValidation.Text(value, "nonce");
            if (nonce.Length != 32 || nonce.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                return null;
            return JsonData.Bytes(JsonData.Object(("protocol", Protocol), ("version", 1), ("nonce", nonce),
                ("diagnostic", JsonData.Object(("version", 2), ("port", tcpPort), ("access", "lan")))));
        }
        catch (FormatException)
        {
            // Discovery is a deliberately silent, bounded rejection surface.
            return null;
        }
    }
}
