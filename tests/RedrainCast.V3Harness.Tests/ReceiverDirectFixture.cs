using System.Net;
using System.Net.Sockets;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using JsonNodeObject = System.Text.Json.Nodes.JsonObject;
using ReceivePacket = RedrainCast.Receive.Core.Packet;

internal static class ReceiverDirectFixture
{
    public static async Task RunAsync(CancellationToken token)
    {
        await RunCaseAsync(Offer.Supported, enabled: true, unsolicited: false, token);
        await RunCaseAsync(Offer.Supported, enabled: false, unsolicited: false, token);
        await RunCaseAsync(Offer.Absent, enabled: true, unsolicited: false, token);
        await RunCaseAsync(Offer.UnsupportedVersion, enabled: true, unsolicited: false, token);
        await RunCaseAsync(Offer.Invalid, enabled: true, unsolicited: false, token);
        await RunCaseAsync(Offer.Supported, enabled: false, unsolicited: true, token);
    }

    private enum Offer { Supported, Absent, UnsupportedVersion, Invalid }

    private static async Task RunCaseAsync(Offer offer, bool enabled, bool unsolicited, CancellationToken token)
    {
        var observer = new DirectTelemetryObserver();
        var playback = new Playback();
        var controlRetired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new ReceiverServer("Direct fixture", playback, notice =>
        {
            if (notice is { State: "Listening", Detail: "Cast resources released; ready for a new sender." } or
                { State: "Cleanup pending", Detail: "Transport closed; receiver resources remain owned until retirement completes." })
                controlRetired.TrySetResult();
        }, bindAddress: IPAddress.Loopback,
            enableSessionTelemetry: enabled, directTelemetryObserver: observer);
        using var client = new TcpClient();
        var acknowledged = offer == Offer.Supported && enabled;
        var wireBatches = new List<TelemetryBatch>();
        System.Text.Json.JsonElement? wireTerminal = null;
        try
        {
            server.Start(false);
            await client.ConnectAsync(IPAddress.Loopback, server.Port, token);
            var stream = client.GetStream();
            var hello = JsonData.Object(("role", "sender"), ("name", "Direct fixture"),
                ("versions", JsonData.Value(new[] { Wire.Version })),
                ("streamRecovery", true), ("streamRecoveryVersion", 2),
                ("audioRecoveryCommitRevision", StreamRecovery.AudioCommitRevision),
                ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
            if (offer == Offer.Supported) hello["sessionTelemetry"] = SessionTelemetryV2.Capability();
            if (offer == Offer.UnsupportedVersion)
                hello["sessionTelemetry"] = JsonData.Object(("version", 3), ("intervalMs", "not inspected"),
                    ("maxBatchBytes", null));
            if (offer == Offer.Invalid) hello["sessionTelemetry"] = null;
            await Wire.WriteAsync(stream, ReceivePacket.Control(PacketType.Hello, 0, hello), token, Wire.Version);
            var reply = await Wire.ReadAsync(stream, token, version: Wire.Version);
            if (offer == Offer.Invalid)
            {
                Require(reply.Type == PacketType.Reject, "Malformed HELLO was not rejected.");
                Require(await stream.ReadAsync(new byte[1], token) == 0, "Rejected control connection stayed open.");
            }
            else
            {
                Require(reply.Type == PacketType.Hello &&
                    SessionTelemetryV2.Negotiated(reply.Object()) == acknowledged, "Incorrect HELLO acknowledgement.");
                var request = Request();
                if (acknowledged || unsolicited) request["sessionTelemetry"] = SessionTelemetryV2.Capability();
                await Wire.WriteAsync(stream, ReceivePacket.Control(PacketType.SessionRequest, 7, request), token, Wire.Version);
                reply = await Wire.ReadAsync(stream, token, version: Wire.Version);
                if (unsolicited)
                    Require(reply.Type == PacketType.Reject, "Unsolicited selection was not rejected.");
                else
                {
                    if (reply.Type != PacketType.SessionAccept)
                        throw new InvalidOperationException("Expected SESSION_ACCEPT; " + Describe(reply));
                    Require(SessionTelemetryV2.Negotiated(reply.Object()) == acknowledged,
                        "SESSION_ACCEPT telemetry capability mismatch.");
                    if (offer == Offer.Supported && enabled)
                        await VerifyLaneOwnershipAsync(server.Port, stream,
                            JsonObject.Text(reply.Object(), "mediaToken", 64), token);
                    await Wire.WriteAsync(stream, ReceivePacket.Control(PacketType.Stop, 7, new { reason = "test" }),
                        token, Wire.Version);
                    while (true)
                    {
                        reply = await Wire.ReadAsync(stream, token, version: Wire.Version);
                        if (reply.Type == PacketType.SessionEnd)
                        {
                            wireTerminal = reply.Object().Clone();
                            break;
                        }
                        if (reply.Type == PacketType.Status)
                        {
                            wireBatches.Add(SessionTelemetryV2.Parse(reply.Payload, TelemetryEndpoint.Receiver, acknowledged));
                            continue;
                        }
                        if (reply.Type == PacketType.Ping)
                        {
                            await Wire.WriteAsync(stream, ReceivePacket.Control(PacketType.Pong, reply.Session,
                                JsonData.Object(("nonce", JsonObject.Number(reply.Object(), "nonce")))),
                                token, Wire.Version);
                            continue;
                        }
                        throw new InvalidOperationException("Unexpected control packet while stopping fixture.");
                    }
                }
                // SESSION_END/REJECT receipt can precede release of the receiver's active control connection.
                await controlRetired.Task.WaitAsync(token);
            }
        }
        finally
        {
            client.Dispose();
            await server.DisposeAsync().AsTask().WaitAsync(token);
        }

        static async Task VerifyLaneOwnershipAsync(int port, NetworkStream control, string owner, CancellationToken token)
        {
            async Task<TcpClient> Attach(string channel, int incarnation)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                await Wire.WriteAsync(client.GetStream(), ReceivePacket.Control(PacketType.Hello, 7,
                    JsonData.Object(("role", "media"), ("channel", channel), ("token", owner),
                        ("incarnation", incarnation))), token);
                return client;
            }
            using var disabled = await Attach("audio", 1);
            Require((await Wire.ReadAsync(disabled.GetStream(), token)).Type == PacketType.Reject,
                "Disabled audio lane was admitted.");
            using var old = await Attach("video", 7);
            var oldAck = await Wire.ReadAsync(old.GetStream(), token);
            Require(oldAck.Type == PacketType.Hello && oldAck.Session == 7 &&
                JsonObject.Text(oldAck.Object(), "channel") == "video" &&
                JsonObject.Number(oldAck.Object(), "incarnation") == 7, "Old lane ACK identity mismatch.");
            using var replacement = await Attach("video", 8);
            var ack = await Wire.ReadAsync(replacement.GetStream(), token);
            Require(ack.Type == PacketType.Hello && ack.Session == 7 &&
                JsonObject.Text(ack.Object(), "channel") == "video" &&
                JsonObject.Number(ack.Object(), "incarnation") == 8, "Replacement ACK identity mismatch.");
            Require(await old.GetStream().ReadAsync(new byte[1], token) == 0, "Old lane remained open.");
            using var stale = await Attach("video", 7);
            Require((await Wire.ReadAsync(stale.GetStream(), token)).Type == PacketType.Reject,
                "Stale incarnation displaced the replacement.");
            var config = JsonData.Object(("codec", "h264"), ("width", 640), ("height", 480),
                ("csd", JsonData.Value(new[] { Convert.ToBase64String(Convert.FromHexString("000000016742001EF40501ED000000016880")) })),
                ("incarnation", 8));
            await Wire.WriteAsync(replacement.GetStream(),
                new ReceivePacket(PacketType.StreamConfig, 7, 1, 1, -1, 0, JsonData.Bytes(config)), token);
            var ready = await Wire.ReadAsync(control, token);
            Require(ready.Type == PacketType.StreamReady && ready.Session == 7 && ready.Track == 1 &&
                ready.Generation == 1 && JsonObject.Number(ready.Object(), "incarnation") == 8,
                "READY did not bind the replacement session, generation and incarnation.");
        }

        await server.ControlWriteObservationCompletion.WaitAsync(token);
        Require(!server.ControlWriteObservationFailed, "Receiver control-write observation failed.");
        Require(!server.HandshakeObservationFailed, "Receiver observation failed.");
        observer.Retire();
        var events = new List<DirectTelemetryObservation>();
        while (observer.TryRead(out var item)) events.Add(item);
        Require(observer.RetiredAndDrained && observer.DroppedCount == 0 &&
            observer.InvalidObservationCount == 0 && observer.RejectedAfterRetireCount == 0 &&
            !observer.CountSaturated, "Receiver handshake evidence incomplete.");
        var writes = events.Where(item => item.Stage == DirectTelemetryStage.Status ||
            item.Stage == DirectTelemetryStage.Terminal && item.ControlType != DirectTelemetryControlType.Reject).ToArray();
        Verify(events.Where(item => item.Stage != DirectTelemetryStage.Status &&
            (item.Stage != DirectTelemetryStage.Terminal || item.ControlType == DirectTelemetryControlType.Reject))
            .ToList(), offer, acknowledged, unsolicited);
        VerifyControlWrites(writes, wireBatches, wireTerminal, acknowledged);
        Require(playback.Opened == (offer != Offer.Invalid && !unsolicited), "Unexpected playback admission.");
        Require(!playback.Opened || playback.Disposed, "Modeled playback was not disposed.");
    }

    private static void VerifyControlWrites(DirectTelemetryObservation[] writes, List<TelemetryBatch> wireBatches,
        System.Text.Json.JsonElement? wireTerminal, bool acknowledged)
    {
        if (!acknowledged)
        {
            Require(writes.Length == 0 && wireBatches.Count == 0, "Unnegotiated telemetry write evidence.");
            return;
        }
        Require(writes.Length == wireBatches.Count + 1 && wireBatches.Count > 0 &&
            writes.All(item => item.LocalEndpoint == TelemetryEndpoint.Receiver && item.ConnectionOrdinal > 0 &&
                item.ConnectionOrdinal == writes[0].ConnectionOrdinal && item.LocalAtNs >= 0 &&
                item.Direction == DirectTelemetryDirection.Outbound && item.Phase == DirectTelemetryPhase.WriteCompleted &&
                item.Provenance == DirectTelemetryProvenance.LocalGeneratedValidated &&
                item.Validation == DirectTelemetryValidation.Valid && item.Issue == DirectTelemetryIssue.None &&
                item.Capability is null), "Incomplete actual receiver write observations.");
        for (var index = 0; index < wireBatches.Count; index++)
        {
            var batch = wireBatches[index];
            var expected = new DirectTelemetryStatusSnapshot(SessionTelemetryV2.Version, batch.Sequence, batch.AtNs,
                batch.Final, batch.Dropped, batch.Coalesced, batch.Omitted, batch.Unsent,
                batch.Current.Count, batch.Events.Count, batch.FirstPressure is not null, batch.FirstFailure is not null);
            Require(writes[index].Stage == DirectTelemetryStage.Status &&
                writes[index].ControlType == DirectTelemetryControlType.Status &&
                writes[index].Status == expected && writes[index].Terminal is null,
                "Actual STATUS projection differs from independently read fixture wire.");
        }
        var end = writes[^1];
        Require(end.Stage == DirectTelemetryStage.Terminal && end.ControlType == DirectTelemetryControlType.SessionEnd &&
            end.Status is null && end.Terminal is not null && wireTerminal.HasValue,
            "Missing actual SESSION_END write.");
        var terminal = end.Terminal!.Value;
        var body = wireTerminal!.Value;
        Require(wireBatches[^1].Final && terminal.FinalSequence.State == DirectTelemetryFieldState.Value &&
            terminal.FinalSequence.JsonKind == DirectTelemetryJsonKind.String &&
            terminal.FinalSequence.Value == wireBatches[^1].Sequence &&
            terminal.FinalSequence.Value!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) ==
                body.GetProperty("finalSeq").GetString() &&
            terminal.CleanupSucceeded.State == DirectTelemetryFieldState.Value &&
            terminal.CleanupSucceeded.JsonKind == DirectTelemetryJsonKind.Boolean &&
            terminal.CleanupSucceeded.Value == body.GetProperty("cleanupSucceeded").GetBoolean() &&
            terminal.FinalSkipReason.State == DirectTelemetryFieldState.Absent &&
            terminal.FinalSkipReason.JsonKind == DirectTelemetryJsonKind.Missing &&
            terminal.FinalSkipReason.Value is null, "Incorrect typed terminal reference or cleanup claim.");
    }

    private static JsonNodeObject Request() => JsonData.Object(
        ("video", JsonData.Object(("codec", "h264"), ("encoder", ""), ("bitrate", 8000000),
            ("maxSize", 1920), ("maxFps", 60), ("displayId", 0), ("orientation", "0"),
            ("crop", null), ("codecOptions", ""))),
        ("audio", JsonData.Object(("enabled", false), ("codec", "raw"), ("encoder", ""),
            ("bitrate", 192000), ("source", "output"), ("codecOptions", ""))),
        ("receiverOrientation", "auto"),
        ("receiverOptions", ReceiverOptionProtocol.WireValue(new(false, 250, null))));

    private static string Describe(ReceivePacket packet)
    {
        var type = Enum.IsDefined(packet.Type) ? packet.Type.ToString() : "unknown";
        if (packet.Type != PacketType.Reject) return "type=" + type;
        try
        {
            if (packet.Object().TryGetProperty("code", out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.String &&
                value.GetString() is "VERSION" or "BUSY" or "UNSUPPORTED_CONFIG" or "PROTOCOL" or
                    "CAPTURE_FAILED" or "AUDIO_FAILED" or "DECODER_FAILED" or "TIMEOUT" or "CONGESTION" or "INTERNAL")
                return "type=Reject code=" + value.GetString();
        }
        catch (ProtocolException) { }
        return "type=Reject code=unknown";
    }

    private static void Verify(List<DirectTelemetryObservation> events, Offer offer, bool acknowledged, bool unsolicited)
    {
        var expected = new List<(DirectTelemetryStage Stage, DirectTelemetryPhase Phase)>
        {
            (DirectTelemetryStage.HelloOffer, DirectTelemetryPhase.ReadCompleted),
            (DirectTelemetryStage.HelloOffer, DirectTelemetryPhase.Validated)
        };
        if (offer != Offer.Invalid)
        {
            expected.Add((DirectTelemetryStage.HelloAck, DirectTelemetryPhase.WriteCompleted));
            expected.Add((DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.ReadCompleted));
            expected.Add((DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.Validated));
            if (!unsolicited)
            {
                expected.Add((DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.Consumed));
                expected.Add((DirectTelemetryStage.SessionAccept, DirectTelemetryPhase.WriteCompleted));
            }
        }
        if (offer == Offer.Invalid || unsolicited)
            expected.Add((DirectTelemetryStage.Terminal, DirectTelemetryPhase.WriteCompleted));

        Require(events.Count == expected.Count &&
            events.Select(item => (item.Stage, item.Phase)).SequenceEqual(expected),
            "Unexpected receiver handshake stages.");
        var ordinal = events[0].ConnectionOrdinal;
        Require(ordinal > 0 && events.All(item => item.LocalEndpoint == TelemetryEndpoint.Receiver &&
            item.ConnectionOrdinal == ordinal && item.LocalAtNs >= 0 &&
            item.Status is null && item.Terminal is null), "Invalid receiver observation correlation.");
        foreach (var item in events)
        {
            var read = item.Phase == DirectTelemetryPhase.ReadCompleted;
            var outbound = item.Phase == DirectTelemetryPhase.WriteCompleted;
            var invalid = item.Phase == DirectTelemetryPhase.Validated &&
                ((offer == Offer.Invalid && item.Stage == DirectTelemetryStage.HelloOffer) ||
                 (unsolicited && item.Stage == DirectTelemetryStage.SessionRequest));
            var type = item.Stage switch
            {
                DirectTelemetryStage.HelloOffer or DirectTelemetryStage.HelloAck => DirectTelemetryControlType.Hello,
                DirectTelemetryStage.SessionRequest => DirectTelemetryControlType.SessionRequest,
                DirectTelemetryStage.SessionAccept => DirectTelemetryControlType.SessionAccept,
                DirectTelemetryStage.Terminal => DirectTelemetryControlType.Reject,
                _ => throw new InvalidOperationException("Unexpected handshake stage.")
            };
            Require(item.ControlType == type &&
                item.Direction == (outbound ? DirectTelemetryDirection.Outbound : DirectTelemetryDirection.Inbound) &&
                item.Provenance == (read ? DirectTelemetryProvenance.UninspectedWire :
                    outbound ? DirectTelemetryProvenance.LocalGeneratedValidated : DirectTelemetryProvenance.ReceivedValidated) &&
                item.Validation == (read ? DirectTelemetryValidation.Uninspected :
                    invalid ? DirectTelemetryValidation.Invalid : DirectTelemetryValidation.Valid) &&
                (invalid ? item.Issue != DirectTelemetryIssue.None : item.Issue == DirectTelemetryIssue.None),
                "Incorrect receiver observation phase or provenance.");
            if (read || invalid || type == DirectTelemetryControlType.Reject)
                Require(item.Capability is null, "Uninspected or rejected observation included a capability.");
            else
            {
                Require(item.Capability is not null, "Validated observation omitted capability.");
                var isOffer = item.Stage == DirectTelemetryStage.HelloOffer;
                var expectedOffer = isOffer ? offer : acknowledged ? Offer.Supported : Offer.Absent;
                bool? selected = item.Stage is DirectTelemetryStage.HelloOffer or DirectTelemetryStage.HelloAck
                    ? null : acknowledged;
                VerifyCapability(item.Capability!.Value, expectedOffer, selected);
            }
        }
    }

    private static void VerifyCapability(DirectTelemetryCapabilitySnapshot capability, Offer offer, bool? selected)
    {
        var outcome = offer switch
        {
            Offer.Absent => DirectTelemetryCapabilityOutcome.Absent,
            Offer.Supported => DirectTelemetryCapabilityOutcome.Supported,
            Offer.UnsupportedVersion => DirectTelemetryCapabilityOutcome.UnsupportedVersion,
            _ => throw new InvalidOperationException("Invalid capability expectation.")
        };
        Require(capability.Outcome == outcome && capability.Selected == selected &&
            capability.ContainerKind == (offer == Offer.Absent ? DirectTelemetryJsonKind.Missing : DirectTelemetryJsonKind.Object),
            "Incorrect capability outcome or selection.");
        if (offer == Offer.Absent)
        {
            Require(capability.Version == default && capability.IntervalMs == default && capability.MaxBatchBytes == default,
                "Absent capability contains invented fields.");
            return;
        }
        Require(capability.Version.State == DirectTelemetryFieldState.Value &&
            capability.Version.JsonKind == DirectTelemetryJsonKind.Number &&
            capability.Version.Value == (offer == Offer.UnsupportedVersion ? 3 : SessionTelemetryV2.Version),
            "Incorrect capability version.");
        if (offer == Offer.UnsupportedVersion)
            Require(capability.IntervalMs == default && capability.MaxBatchBytes == default,
                "Unsupported version exposed unvalidated fields.");
        else
            Require(capability.IntervalMs.State == DirectTelemetryFieldState.Value &&
                capability.IntervalMs.JsonKind == DirectTelemetryJsonKind.Number &&
                capability.IntervalMs.Value == SessionTelemetryV2.IntervalMs &&
                capability.MaxBatchBytes.State == DirectTelemetryFieldState.Value &&
                capability.MaxBatchBytes.JsonKind == DirectTelemetryJsonKind.Number &&
                capability.MaxBatchBytes.Value == SessionTelemetryV2.MaximumBatchBytes,
                "Incorrect supported capability parameters.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Playback : IPlaybackFactory, IStreamRecoveryPlayback
    {
        public string Description => "Modeled direct handshake fixture";
        public bool SupportsStreamRecovery => true;
        public long? DecodedRecoveryKeyPtsUs => null;
        public long? FirstRecoverySourceAudioPtsUs => null;
        public ValueTask ConfigureRecoveryTrackAsync(ReceivePacket configuration, bool midstream, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureRecoveryAsync(ReceivePacket video, ReceivePacket? audio, bool midstream, CancellationToken token) => ValueTask.CompletedTask;
        public void SetRecoveryKey(long pts) { }
        public void SetAudioRecoveryCutoff(long pts) { }
        public ValueTask RetireRecoveryTrackAsync(uint track) => ValueTask.CompletedTask;
        public bool Opened { get; private set; }
        public bool Disposed { get; private set; }
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken cancellationToken)
        {
            Opened = true;
            return ValueTask.FromResult<IPlayback>(this);
        }
        public ValueTask ConfigureAsync(ReceivePacket configuration, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask PresentAsync(ReceivePacket media, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
