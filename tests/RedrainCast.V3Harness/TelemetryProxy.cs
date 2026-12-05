using System.Net;
using System.Net.Sockets;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;

// Test-only loopback observer. Media streams are copied without interpretation.
internal sealed class TelemetryProxy : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly List<Task> connections = [];
    private readonly int destination;
    private readonly bool suppressOffer;
    private readonly bool suppressAck;
    private readonly Task accepting;

    public TelemetryProxy(int destination, bool suppressOffer, bool suppressAck)
    {
        this.destination = destination;
        this.suppressOffer = suppressOffer;
        this.suppressAck = suppressAck;
        listener.Start(32);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        accepting = AcceptAsync();
    }

    public int Port { get; }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                var task = HandleAsync(client);
                lock (connections) connections.Add(task);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (stop.IsCancellationRequested) { }
        catch (SocketException) when (stop.IsCancellationRequested) { }
    }

    private async Task HandleAsync(TcpClient incoming)
    {
        using (incoming)
        using (var outgoing = new TcpClient())
        {
            try
            {
                incoming.NoDelay = true;
                await outgoing.ConnectAsync(IPAddress.Loopback, destination, stop.Token);
                outgoing.NoDelay = true;
                var fromSender = incoming.GetStream();
                var fromReceiver = outgoing.GetStream();
                var first = await Wire.ReadAsync(fromSender, stop.Token, version: Wire.Version);
                var control = first.Type == PacketType.Hello &&
                    first.Object().GetProperty("role").GetString() == "sender";
                if (control)
                {
                    using var forwarding = new SemaphoreSlim(1, 1);
                    var offered = Capability(first.Object()).Supported;
                    if (suppressOffer && offered)
                    {
                        var body = JsonNode.Parse(first.Payload)!.AsObject();
                        body.Remove("sessionTelemetry");
                        first = first with { Payload = JsonSerializer.SerializeToUtf8Bytes(body) };
                    }
                    await Wire.WriteAsync(fromReceiver, first, stop.Token, Wire.Version);
                    ObserveHandshake("helloOffer", first, suppressOffer && offered);
                    var evidence = new TelemetryEvidenceTracker(TelemetryEndpoint.Receiver, true);
                    await Task.WhenAll(
                        RelayControl(fromSender, fromReceiver, outgoing, true, evidence, forwarding),
                        RelayControl(fromReceiver, fromSender, incoming, false, evidence, forwarding));
                }
                else
                {
                    await Wire.WriteAsync(fromReceiver, first, stop.Token, Wire.Version);
                    await Task.WhenAll(CopyMedia(fromSender, fromReceiver, outgoing),
                        CopyMedia(fromReceiver, fromSender, incoming));
                }
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                if (!stop.IsCancellationRequested && error is not EndOfStreamException)
                    Harness.Emit(new { @event = "telemetryProxyError", error = error.GetType().Name });
            }
        }
    }

    private async Task CopyMedia(Stream input, Stream output, TcpClient destinationClient)
    {
        await input.CopyToAsync(output, stop.Token);
        destinationClient.Client.Shutdown(SocketShutdown.Send);
    }

    private async Task RelayControl(Stream input, Stream output, TcpClient destinationClient,
        bool senderToReceiver, TelemetryEvidenceTracker evidence, SemaphoreSlim forwarding)
    {
        try
        {
            while (true)
            {
                var packet = await Wire.ReadAsync(input, stop.Token, version: Wire.Version);
                var suppressed = !senderToReceiver && packet.Type == PacketType.Hello &&
                    suppressAck && Capability(packet.Object()).Supported;
                if (suppressed)
                {
                    var body = JsonNode.Parse(packet.Payload)!.AsObject();
                    body.Remove("sessionTelemetry");
                    packet = packet with { Payload = JsonSerializer.SerializeToUtf8Bytes(body) };
                }
                await ForwardAsync(forwarding, () => Wire.WriteAsync(output, packet, stop.Token, Wire.Version).AsTask(),
                    () => ObserveForwarded(packet, senderToReceiver, suppressed, evidence), stop.Token);
            }
        }
        catch (EndOfStreamException)
        {
            destinationClient.Client.Shutdown(SocketShutdown.Send);
        }
    }

    private static async Task ForwardAsync(SemaphoreSlim forwarding, Func<Task> write, Action observe, CancellationToken token)
    {
        await forwarding.WaitAsync(token);
        try
        {
            await write();
            observe();
        }
        finally { forwarding.Release(); }
    }

    private static void ObserveForwarded(Packet packet, bool senderToReceiver, bool suppressed,
        TelemetryEvidenceTracker evidence)
    {
        var stage = (senderToReceiver, packet.Type) switch
        {
            (false, PacketType.Hello) => "helloAck",
            (true, PacketType.SessionRequest) => "sessionRequest",
            (false, PacketType.SessionAccept) => "sessionAccept",
            _ => null
        };
        if (stage is not null)
            ObserveHandshake(stage, packet, suppressed);
        if (senderToReceiver) return;
        if (packet.Type == PacketType.Status &&
            packet.Object().TryGetProperty("state", out var state) && state.GetString() == "session-telemetry")
        {
            var batch = evidence.Accept(packet.Payload);
            Harness.Emit(new { @event = "telemetryBatch", seq = batch.Sequence.ToString(CultureInfo.InvariantCulture), batch.Final });
        }
        else if (packet.Type is PacketType.Stop or PacketType.SessionEnd or PacketType.Error)
        {
            var body = packet.Object();
            var finalSeqPresent = body.TryGetProperty("finalSeq", out _);
            var cleanupSucceededPresent = body.TryGetProperty("cleanupSucceeded", out _);
            var finalSkipReasonPresent = body.TryGetProperty("finalSkipReason", out _);
            var hasReference = finalSeqPresent || cleanupSucceededPresent || finalSkipReasonPresent;
            if (hasReference)
            {
                evidence.AcceptTerminal(body);
                var terminal = evidence.Terminal!;
                Harness.Emit(new { @event = "telemetryTerminal", type = packet.Type.ToString(),
                    finalSeq = terminal.FinalSequence?.ToString(CultureInfo.InvariantCulture), terminal.CleanupSucceeded,
                    finalSeqPresent, cleanupSucceededPresent, finalSkipReasonPresent,
                    finalMatched = terminal.FinalSequence is not null && terminal.FinalSequence == evidence.FinalSequence,
                    complete = evidence.Complete });
            }
            else Harness.Emit(new { @event = "telemetryTerminal", type = packet.Type.ToString(),
                finalSeq = (string?)null, cleanupSucceeded = (bool?)null, finalSeqPresent,
                cleanupSucceededPresent, finalSkipReasonPresent, finalMatched = false, complete = false });
        }
    }

    private static (bool Present, string? Type, int? Version, bool Supported, string? Reason) Capability(JsonElement body)
    {
        var exists = body.TryGetProperty("sessionTelemetry", out var value);
        var type = exists ? value.ValueKind.ToString().ToLowerInvariant() : null;
        int? version = null;
        if (exists && value.ValueKind == JsonValueKind.Object &&
            value.TryGetProperty("version", out var member) && member.ValueKind == JsonValueKind.Number &&
            member.GetRawText().IndexOfAny(['.', 'e', 'E']) < 0 && member.TryGetInt32(out var number))
            version = number;
        try
        {
            var supported = SessionTelemetryV2.Negotiated(body);
            var reason = !exists || supported ? null :
                version != SessionTelemetryV2.Version ? "unsupported-version" : "unsupported-parameters";
            return (exists, type, version, supported, reason);
        }
        catch (FormatException)
        {
            return (exists, type, version, false, "invalid");
        }
    }

    private static void ObserveHandshake(string stage, Packet packet, bool suppressed)
    {
        var capability = Capability(packet.Object());
        Harness.Emit(new { @event = "telemetryHandshake", stage, present = capability.Supported, suppressed,
            fieldPresence = capability.Present ? "present" : "absent", fieldType = capability.Type,
            capabilityVersion = capability.Version, unsupportedReason = capability.Reason });
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        listener.Stop();
        await accepting;
        Task[] tasks;
        lock (connections) tasks = [.. connections];
        await Task.WhenAll(tasks);
        stop.Dispose();
    }
}
