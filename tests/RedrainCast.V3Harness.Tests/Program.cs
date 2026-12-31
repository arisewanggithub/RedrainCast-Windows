using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;

if (args.Length is < 1 or > 2 || args.Length == 2 && args[1] != "--direct-only")
    throw new ArgumentException("Supply the built V4 modeled harness DLL path and optional --direct-only.");
using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
await VerifyV3WireRejection(limit.Token);
VerifyReceiverControlContract(args[0]);
VerifySenderLocalIntakeContract(args[0]);
await VerifyProxyForwardingOrder(args[0], limit.Token);
await VerifyTelemetryRoundtrip(args[0], "telemetry-supported", limit.Token, observeIntake: true);
await VerifyTelemetryRoundtrip(args[0], "telemetry-fallback", limit.Token, observeIntake: true);
await VerifyDirectNoOfferRoundtrip(args[0], limit.Token, observeIntake: true);
await VerifySenderIntakeFlags(args[0], limit.Token);
await VerifyEarlyCancellation(args[0], limit.Token);
if (args.Length == 2)
{
    await VerifyDirectSenderWire(args[0], false, limit.Token);
    await VerifyDirectSenderWire(args[0], true, limit.Token);
    await VerifyDirectSenderWire(args[0], true, limit.Token, "unsupportedVersion");
    await VerifyDirectSenderWire(args[0], true, limit.Token, "unsupportedParameters");
    await VerifyDirectSenderWire(args[0], true, limit.Token, "invalid");
    await VerifyDirectSenderWire(args[0], true, limit.Token, "absent", invalidAcceptance: true);
    await VerifyDirectSenderWire(args[0], true, limit.Token, acceptanceKind: "unsupportedVersion");
    await VerifyDirectSenderWire(args[0], true, limit.Token, acceptanceKind: "unsupportedParameters");
    await VerifyDirectSenderWire(args[0], true, limit.Token, acceptanceKind: "invalid");
    await ReceiverDirectFixture.RunAsync(limit.Token);
    await VerifyTelemetryRoundtrip(args[0], "telemetry-supported", limit.Token);
    await VerifyTelemetryRoundtrip(args[0], "telemetry-fallback", limit.Token);
    await VerifyDirectNoOfferRoundtrip(args[0], limit.Token);
    await VerifyFallbackWireObservations(args[0], limit.Token);
    Console.WriteLine("Direct sender control-write evidence passed.");
    Console.WriteLine("Direct receiver handshake evidence passed.");
    Console.WriteLine("Direct receiver control-write serialization and local evidence passed.");
    Console.WriteLine("Direct sender local intake opt-in evidence passed.");
    return;
}
await using var receiver = new Child(args[0], "receiver", "test-run", "dual-track");
Child? sender = null;
try
{
    var ready = await receiver.Next(e => Is(e, "ready"), limit.Token);
    Require(ready.GetProperty("protocol").GetInt32() == Wire.Version, "receiver protocol");
    Require(ready.GetProperty("modeled").GetBoolean() && ready.GetProperty("bindAddress").GetString() == "127.0.0.1", "receiver metadata");
    CheckRuntime(receiver, ready);
    var port = ready.GetProperty("port").GetInt32();
    await VerifyRotationHello(port, true, limit.Token);
    await VerifyRotationHello(port, false, limit.Token);
    await VerifyRotationHello(port, null, limit.Token);
    sender = new Child(args[0], "sender", ready.GetProperty("port").GetInt32().ToString(), "test-run", "dual-track");
    var senderReady = await sender.Next(e => Is(e, "ready"), limit.Token);
    Require(senderReady.GetProperty("modeled").GetBoolean() && senderReady.GetProperty("connectAddress").GetString() == "127.0.0.1", "sender metadata");
    Require(senderReady.GetProperty("protocol").GetInt32() == Wire.Version, "sender protocol");
    CheckRuntime(sender, senderReady);
    Require(!senderReady.GetProperty("telemetryWorkerEnabled").GetBoolean(), "unexpected telemetry worker");
    await sender.Next(e => Is(e, "sessionAccepted"), limit.Token);
    var firstVideo = await receiver.Next(e => Packet(e, 1, 1), limit.Token);
    var firstAudio = await receiver.Find(e => Packet(e, 2, 1), limit.Token);
    await receiver.Send("""{"id":"video-fail","command":"fail","track":1}""");
    await receiver.Next(e => Is(e, "armed") && Track(e) == 1, limit.Token);
    await receiver.Next(e => Is(e, "injectedFailure") && Track(e) == 1, limit.Token);
    await receiver.Next(e => Is(e, "recoveryHeld") && Track(e) == 1 && Incarnation(e) == 2, limit.Token);
    await receiver.Next(e => Packet(e, 2, 1) && Incarnation(e) == 1, limit.Token);
    await receiver.Send("""{"id":"video-release","command":"release","track":1}""");
    var secondVideo = await receiver.Next(e => Packet(e, 1, 1) && Incarnation(e) == 2 && (e.GetProperty("flags").GetInt32() & 1) != 0, limit.Token);
    var videoProof = await sender.Next(e => Recovery(e, 1, 1) && e.GetProperty("ptsUs").GetString() == secondVideo.GetProperty("ptsUs").GetString(), limit.Token);
    Require(videoProof.GetProperty("ptsUs").GetString() == secondVideo.GetProperty("ptsUs").GetString(), "video proof PTS");
    await receiver.Send("""{"id":"audio-fail","command":"fail","track":2}""");
    await receiver.Next(e => Is(e, "armed") && Track(e) == 2, limit.Token);
    await receiver.Next(e => Is(e, "injectedFailure") && Track(e) == 2, limit.Token);
    await receiver.Next(e => Is(e, "recoveryHeld") && Track(e) == 2 && Incarnation(e) == 2, limit.Token);
    await receiver.Next(e => Packet(e, 1, 1) && Incarnation(e) == 2, limit.Token);
    await receiver.Send("""{"id":"audio-release","command":"release","track":2}""");
    var secondAudio = await receiver.Next(e => Packet(e, 2, 1) && Incarnation(e) == 2, limit.Token);
    var packetPts = long.Parse(secondAudio.GetProperty("ptsUs").GetString()!);
    var audioProof = await sender.Next(e => Recovery(e, 2, 1) &&
        long.Parse(e.GetProperty("ptsUs").GetString()!) >= packetPts, limit.Token);
    var proofPts = long.Parse(audioProof.GetProperty("ptsUs").GetString()!);
    Require(proofPts >= packetPts && proofPts < packetPts + 20_000, "audio proof PTS");
    foreach (var packet in new[] { firstVideo, firstAudio, secondVideo, secondAudio })
    {
        var source = await sender.FindSource(packet, limit.Token);
        Require(source.GetProperty("payloadSha256").GetString() == packet.GetProperty("payloadSha256").GetString(),
            "source payload mismatch");
    }
    await sender.Send("""{"id":"sender-stop","command":"stop"}""");
    var senderResult = await sender.Next(e => Is(e, "result"), limit.Token);
    CheckResult(senderResult, "pass", "partial", "complete");
    await sender.Wait(limit.Token);
    await receiver.Find(e => Is(e, "playbackDisposed"), limit.Token);
    await receiver.Find(e => Is(e, "sessionEndSent"), limit.Token);
    await receiver.Find(e => Is(e, "sessionRetired"), limit.Token);
    await receiver.Send("""{"id":"receiver-stop","command":"stop"}""");
    var receiverResult = await receiver.Next(e => Is(e, "result"), limit.Token);
    CheckResult(receiverResult, "pass", "complete", "complete");
    await receiver.Wait(limit.Token);
    var receiverEvents = receiver.Events.ToArray();
    foreach (var (id, effect, track) in new[]
    {
        ("video-fail", "injectedFailure", 1), ("audio-fail", "injectedFailure", 2),
        ("video-release", "packet", 1), ("audio-release", "packet", 2)
    })
    {
        var acknowledgement = Array.FindIndex(receiverEvents, e =>
            (Is(e, "armed") || Is(e, "ack")) && e.GetProperty("id").GetString() == id);
        var resulting = Array.FindIndex(receiverEvents, e => Is(e, effect) && Track(e) == track &&
            (effect != "packet" || Incarnation(e) == 2));
        Require(acknowledgement >= 0 && resulting > acknowledgement, id + " effect preceded acknowledgement");
    }
    await VerifyTelemetryRoundtrip(args[0], "telemetry-supported", limit.Token);
    await VerifyTelemetryRoundtrip(args[0], "telemetry-fallback", limit.Token);
    await VerifyTelemetryRoundtrip(args[0], "telemetry-fault-strip-offer", limit.Token);
    await VerifyTelemetryRoundtrip(args[0], "telemetry-no-ack", limit.Token);
    await VerifyFallbackWireObservations(args[0], limit.Token);
    await VerifyDirectSenderWire(args[0], false, limit.Token);
    await VerifyDirectSenderWire(args[0], true, limit.Token);
    await VerifyDirectNoOfferRoundtrip(args[0], limit.Token);
    Require(sender.Events.Any(e => Is(e, "sourceDisposed") && Track(e) == 1), "video not disposed");
    Require(sender.Events.Any(e => Is(e, "sourceDisposed") && Track(e) == 2), "audio not disposed");
    foreach (var e in sender.Events.Concat(receiver.Events))
    {
        Require(e.GetProperty("runId").GetString() == "test-run" && e.GetProperty("scenario").GetString() == "dual-track", "correlation");
        Require(!e.TryGetProperty("payloadBase64", out _), "raw payload exposed");
        if (e.TryGetProperty("ptsUs", out var pts))
            Require(pts.ValueKind == JsonValueKind.String && Regex.IsMatch(pts.GetString()!, @"\A(?:0|-?[1-9][0-9]*)\z"), "noncanonical PTS");
    }
    await using var invalid = new Child(args[0], "receiver", "invalid-run", "dual-track");
    await invalid.Next(e => Is(e, "ready"), limit.Token);
    await invalid.Send("""{"id":"same","command":"fail","track":1}""");
    await invalid.Next(e => Is(e, "armed"), limit.Token);
    await invalid.Send("""{"id":"same","command":"fail","track":2}""");
    var rejected = await invalid.Next(e => Is(e, "result"), limit.Token);
    CheckResult(rejected, "fail", "incomplete", "complete");
    await invalid.Wait(limit.Token, expectedExit: 1);
    await using var unknown = new Child(args[0], "receiver", "invalid-run", "dual-track");
    await unknown.Next(e => Is(e, "ready"), limit.Token);
    await unknown.Send("""{"id":"unknown","command":"other"}""");
    var unknownResult = await unknown.Next(e => Is(e, "result"), limit.Token);
    CheckResult(unknownResult, "fail", "incomplete", "complete");
    await unknown.Wait(limit.Token, expectedExit: 1);
    await using var oversized = new Child(args[0], "receiver", "invalid-run", "dual-track");
    await oversized.Next(e => Is(e, "ready"), limit.Token);
    await oversized.Send(new string('é', 2049));
    var oversizedResult = await oversized.Next(e => Is(e, "result"), limit.Token);
    CheckResult(oversizedResult, "fail", "incomplete", "complete");
    Require(oversizedResult.GetProperty("error").GetString() == "InvalidDataException", "UTF-8 byte limit");
    await oversized.Wait(limit.Token, expectedExit: 1);
    await using var missingRuntime = new Child(args[0], true, "receiver", "missing-runtime", "dual-track");
    var missingResult = await missingRuntime.Next(e => Is(e, "result"), limit.Token);
    CheckResult(missingResult, "fail", "incomplete", "complete");
    Require(missingResult.GetProperty("error").GetString() == "RuntimeEvidenceUnavailableException", "missing runtime error");
    await missingRuntime.Wait(limit.Token, expectedExit: 1);
    Require(!missingRuntime.Events.Any(e => Is(e, "ready")), "runtime failure emitted ready");
    using var missingListener = new TcpListener(IPAddress.Loopback, 0);
    missingListener.Start();
    var missingPort = ((IPEndPoint)missingListener.LocalEndpoint).Port;
    await using var missingSender = new Child(args[0], true, "sender", missingPort.ToString(), "missing-sender", "telemetry-fallback");
    var missingSenderResult = await missingSender.Next(e => Is(e, "result"), limit.Token);
    CheckResult(missingSenderResult, "fail", "incomplete", "complete");
    Require(missingSenderResult.GetProperty("error").GetString() == "RuntimeEvidenceUnavailableException", "missing sender runtime error");
    await missingSender.Wait(limit.Token, expectedExit: 1);
    Require(!missingSender.Events.Any(e => Is(e, "ready")) && !missingListener.Pending(),
        "runtime failure emitted ready or connected");
    await using var cancelledReceiver = new Child(args[0], "receiver", "cancel-run", "dual-track");
    var cancelReady = await cancelledReceiver.Next(e => Is(e, "ready"), limit.Token);
    await using var cancelledSender = new Child(args[0], "sender", cancelReady.GetProperty("port").GetInt32().ToString(), "cancel-run", "dual-track");
    await cancelledSender.Next(e => Is(e, "sessionAccepted"), limit.Token);
    await cancelledReceiver.Next(e => Packet(e, 1, 1), limit.Token);
    await cancelledSender.Send("""{"id":"cancel-sender","command":"cancel"}""");
    var cancelledSenderResult = await cancelledSender.Next(e => Is(e, "result"), limit.Token);
    CheckResult(cancelledSenderResult, "cancelled", "incomplete", "complete");
    await cancelledSender.Wait(limit.Token, expectedExit: 1);
    await cancelledReceiver.Find(e => Is(e, "sessionRetired"), limit.Token);
    await cancelledReceiver.Send("""{"id":"cancel-receiver","command":"cancel"}""");
    var cancelledReceiverResult = await cancelledReceiver.Next(e => Is(e, "result"), limit.Token);
    CheckResult(cancelledReceiverResult, "cancelled", "incomplete", "complete");
    await cancelledReceiver.Wait(limit.Token, expectedExit: 1);
    await using var eof = new Child(args[0], "receiver", "eof-run", "dual-track");
    await eof.Next(e => Is(e, "ready"), limit.Token);
    eof.CloseInput();
    var eofResult = await eof.Next(e => Is(e, "result"), limit.Token);
    CheckResult(eofResult, "fail", "incomplete", "complete");
    await eof.Wait(limit.Token, expectedExit: 1);
    using var unusedListener = new TcpListener(IPAddress.Loopback, 0);
    unusedListener.Start();
    var unusedPort = ((IPEndPoint)unusedListener.LocalEndpoint).Port;
    unusedListener.Stop();
    await using var failedSender = new Child(args[0], "sender", unusedPort.ToString(), "failure-run", "dual-track");
    var failedResult = await failedSender.Next(e => Is(e, "result"), limit.Token);
    CheckResult(failedResult, "fail", "incomplete", "unknown");
    await failedSender.Wait(limit.Token, expectedExit: 1);
    await using var killed = new Child(args[0], "receiver", "killed-run", "dual-track");
    await killed.Next(e => Is(e, "ready"), limit.Token);
    await killed.Kill(limit.Token);
    Require(!killed.Events.Any(e => Is(e, "result")), "abrupt child unexpectedly reported a result");
    Console.WriteLine("V4 process roundtrip, independent recovery, source evidence and cleanup passed.");
}
catch
{
    Console.Error.WriteLine("Receiver events (last 100): " + string.Join('\n', receiver.Events.TakeLast(100).Select(e => e.ToString())));
    if (sender is not null) Console.Error.WriteLine("Sender events (last 100): " + string.Join('\n', sender.Events.Where(e => !Is(e, "source")).TakeLast(100).Select(e => e.ToString())));
    throw;
}
finally { if (sender is not null) await sender.DisposeAsync(); }

static bool Is(JsonElement e, string name) => e.TryGetProperty("event", out var value) && value.GetString() == name;
static async Task VerifyV3WireRejection(CancellationToken token)
{
    using var output = new MemoryStream();
    try
    {
        await Wire.WriteAsync(output, RedrainCast.Receive.Core.Packet.Control(PacketType.Hello, 0,
            JsonData.Object(("role", "sender"))), token, 3);
        throw new InvalidOperationException("V3 writer accepted.");
    }
    catch (ArgumentOutOfRangeException) { }
    Require(output.Length == 0, "V3 writer emitted bytes.");
    using var input = new MemoryStream(new byte[] { 0x53, 0x43, 0x50, 0x59, 0, 3 });
    try
    {
        await Wire.ReadAsync(input, token);
        throw new InvalidOperationException("V3 header accepted.");
    }
    catch (RedrainCast.Receive.Core.ProtocolException error) when (error.Code == "VERSION") { }
}
static void CheckRuntime(Child child, JsonElement ready)
{
    Require(ready.GetProperty("runtimeVersion").GetString() == Environment.Version.ToString(), "runtime version");
    Require(ready.GetProperty("processArchitecture").GetString() ==
        RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "process architecture");
    var directory = ready.GetProperty("runtimeDirectory").GetString()!;
    Require(Path.IsPathFullyQualified(directory) &&
        string.Equals(Path.TrimEndingDirectorySeparator(directory),
            Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory()), StringComparison.OrdinalIgnoreCase),
        "runtime directory");
    var path = ready.GetProperty("hostfxrPath").GetString()!;
    Require(Path.IsPathFullyQualified(path), "hostfxr path is not absolute");
    using var process = Process.GetProcessById(child.Pid);
    var modules = process.Modules.Cast<ProcessModule>()
        .Where(module => string.Equals(module.ModuleName, "hostfxr.dll", StringComparison.OrdinalIgnoreCase))
        .ToArray();
    Require(modules.Length == 1 && string.Equals(Path.GetFullPath(modules[0].FileName),
        Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase), "hostfxr is not the loaded module");
}

static async Task VerifyDirectSenderWire(string dll, bool offerEnabled, CancellationToken token,
    string acknowledgementKind = "absent", bool invalidAcceptance = false, string acceptanceKind = "absent")
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var scenario = offerEnabled ? "telemetry-supported" : "telemetry-fallback";
    await using var sender = new Child(dll, "sender", port.ToString(), "direct-wire", scenario);
    var ready = await sender.Next(e => Is(e, "ready"), token);
    CheckRuntime(sender, ready);
    Require(ready.GetProperty("telemetryWorkerEnabled").GetBoolean() == offerEnabled, "unexpected worker configuration");
    using var control = await listener.AcceptTcpClientAsync(token);
    var stream = control.GetStream();
    var offer = await Wire.ReadAsync(stream, token, version: Wire.Version);
    Require(offer.Type == PacketType.Hello &&
        offer.Object().TryGetProperty("sessionTelemetry", out _) == offerEnabled &&
        SessionTelemetryV2.Negotiated(offer.Object()) == offerEnabled, "incorrect sender HELLO offer");
    var acknowledgement = JsonData.Object(("role", "receiver"), ("name", "no-offer fixture"),
        ("versions", JsonData.Value(new[] { Wire.Version })), ("uncappedFps", true),
        ("streamRecovery", true), ("streamRecoveryVersion", 2), ("videoClockVersion", 1),
        ("audioRecoveryCommitRevision", StreamRecovery.AudioCommitRevision),
        ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
    if (acknowledgementKind == "unsupportedVersion")
        acknowledgement["sessionTelemetry"] = JsonData.Object(("version", 3), ("intervalMs", null), ("maxBatchBytes", "not inspected"));
    else if (acknowledgementKind == "unsupportedParameters")
        acknowledgement["sessionTelemetry"] = JsonData.Object(("version", 2), ("intervalMs", 2000), ("maxBatchBytes", 8192));
    else if (acknowledgementKind == "invalid")
        acknowledgement["sessionTelemetry"] = null;
    await Wire.WriteAsync(stream, RedrainCast.Receive.Core.Packet.Control(PacketType.Hello, 0, acknowledgement),
        token, Wire.Version);
    if (acknowledgementKind == "invalid")
    {
        var result = await sender.Next(e => Is(e, "result"), token);
        Require(result.GetProperty("status").GetString() == "fail", "invalid ACK did not fail");
        await sender.Wait(token, expectedExit: 1);
        CheckInvalidSenderHandshake(sender, "helloAck");
        return;
    }
    var request = await Wire.ReadAsync(stream, token, version: Wire.Version);
    Require(request.Type == PacketType.SessionRequest && !request.Object().TryGetProperty("sessionTelemetry", out _),
        "sender selected telemetry");
    var queueOptions = new ReceiverOptions(false, 2000, 2000);
    Require(ReceiverOptionProtocol.Parse(request.Object(), ReceiverOptionCapabilities.Implemented) == queueOptions,
        "sender did not request 2000 ms for each track");
    var acceptance = JsonData.Object(("tracks", JsonData.Value(new[] { 1, 2 })),
        ("mediaToken", invalidAcceptance ? "invalid" : new string('A', 64)),
        ("receiverOptions", ReceiverOptionProtocol.WireValue(queueOptions)));
    if (acceptanceKind == "unsupportedVersion")
        acceptance["sessionTelemetry"] = JsonData.Object(("version", 3), ("intervalMs", null), ("maxBatchBytes", "not inspected"));
    else if (acceptanceKind == "unsupportedParameters")
        acceptance["sessionTelemetry"] = JsonData.Object(("version", 2), ("intervalMs", 2000), ("maxBatchBytes", 8192));
    else if (acceptanceKind == "invalid")
        acceptance["sessionTelemetry"] = null;
    await Wire.WriteAsync(stream, RedrainCast.Receive.Core.Packet.Control(PacketType.SessionAccept, request.Session, acceptance),
        token, Wire.Version);
    if (invalidAcceptance || acceptanceKind == "invalid")
    {
        var result = await sender.Next(e => Is(e, "result"), token);
        Require(result.GetProperty("status").GetString() == "fail", "invalid ACCEPT did not fail");
        await sender.Wait(token, expectedExit: 1);
        CheckInvalidSenderHandshake(sender, "sessionAccept");
        return;
    }
    await sender.Next(e => Is(e, "sessionAccepted"), token);
    await sender.Send("""{"id":"cancel-fixture","command":"cancel"}""");
    while (true)
    {
        var packet = await Wire.ReadAsync(stream, token, version: Wire.Version);
        if (packet.Type == PacketType.Ping)
        {
            await Wire.WriteAsync(stream, RedrainCast.Receive.Core.Packet.Control(PacketType.Pong, packet.Session,
                JsonData.Object(("nonce", JsonObject.Number(packet.Object(), "nonce")))), token, Wire.Version);
            continue;
        }
        Require(packet.Type == PacketType.Stop && !packet.Object().TryGetProperty("finalSeq", out _) &&
            !packet.Object().TryGetProperty("finalSkipReason", out _), "unexpected no-offer control");
        await Wire.WriteAsync(stream, RedrainCast.Receive.Core.Packet.Control(PacketType.SessionEnd, packet.Session,
            JsonData.Object(("reason", "user"))), token, Wire.Version);
        break;
    }
    CheckResult(await sender.Next(e => Is(e, "result"), token), "cancelled", "incomplete", "complete");
    await sender.Wait(token, expectedExit: 1);
    CheckDirectWrites(sender, offerEnabled, false);
    CheckSenderHandshake(sender, acknowledgementKind, acceptanceKind);
}

static async Task VerifyDirectNoOfferRoundtrip(string dll, CancellationToken token, bool observeIntake = false)
{
    await using var receiver = new Child(dll, "receiver", "no-offer-run", "telemetry-supported");
    var ready = await receiver.Next(e => Is(e, "ready"), token);
    CheckRuntime(receiver, ready);
    var senderArgs = new[] { "sender", ready.GetProperty("port").GetInt32().ToString(), "no-offer-run", "telemetry-fallback" };
    await using var sender = new Child(dll, observeIntake ? senderArgs.Append("--observe-intake").ToArray() : senderArgs);
    var senderReady = await sender.Next(e => Is(e, "ready"), token);
    CheckRuntime(sender, senderReady);
    Require(!senderReady.GetProperty("telemetryWorkerEnabled").GetBoolean(), "no-offer worker enabled");
    await sender.Next(e => Is(e, "sessionAccepted"), token);
    await receiver.Next(e => Packet(e, 1, 1), token);
    await receiver.Find(e => Packet(e, 2, 1), token);
    await sender.Send("""{"id":"stop-no-offer","command":"stop"}""");
    CheckResult(await sender.Next(e => Is(e, "result"), token), "pass", "partial", "complete");
    await sender.Wait(token);
    CheckSenderLocalIntake(sender, senderReady, observeIntake, false, "no-offer-run", "telemetry-fallback");
    CheckDirectWrites(sender, false, false);
    CheckSenderHandshake(sender, "absent", "absent");
    await receiver.Find(e => Is(e, "sessionRetired"), token);
    await receiver.Send("""{"id":"stop-receiver","command":"stop"}""");
    CheckResult(await receiver.Next(e => Is(e, "result"), token), "pass", "complete", "complete");
    await receiver.Wait(token);
    CheckDirectReceiver(receiver, false, false, "no-offer-run", "telemetry-supported");
    Require(!sender.Events.Concat(receiver.Events).Any(e => Is(e, "telemetryHandshake")),
        "direct no-offer run unexpectedly used a telemetry observer");
}

static async Task VerifyFallbackWireObservations(string dll, CancellationToken token)
{
    await using var receiver = new Child(dll, "receiver", "fallback-wire", "telemetry-fallback");
    var ready = await receiver.Next(e => Is(e, "ready"), token);
    var port = ready.GetProperty("port").GetInt32();
    foreach (var kind in new[] { "absent", "unsupported-version", "unsupported-parameters" })
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = client.GetStream();
        var hello = JsonData.Object(("role", "sender"), ("name", "wire fixture"),
            ("versions", JsonData.Value(new[] { Wire.Version })), ("streamRecovery", true), ("streamRecoveryVersion", 2),
            ("audioRecoveryCommitRevision", StreamRecovery.AudioCommitRevision));
        if (kind == "unsupported-version")
            hello["sessionTelemetry"] = JsonData.Object(("version", 3));
        else if (kind == "unsupported-parameters")
            hello["sessionTelemetry"] = JsonData.Object(("version", 2), ("intervalMs", 2000), ("maxBatchBytes", 8192));
        await Wire.WriteAsync(stream, RedrainCast.Receive.Core.Packet.Control(PacketType.Hello, 0, hello), token, Wire.Version);
        var ack = await Wire.ReadAsync(stream, token, version: Wire.Version);
        Require(ack.Type == PacketType.Hello && !ack.Object().TryGetProperty("sessionTelemetry", out _), "declining receiver acknowledged capability");
        await Wire.WriteAsync(stream, RedrainCast.Receive.Core.Packet.Control(PacketType.Stop, 0,
            JsonData.Object(("reason", "user"))), token, Wire.Version);
        Require((await Wire.ReadAsync(stream, token, version: Wire.Version)).Type == PacketType.SessionEnd,
            "setup stop not acknowledged");
    }

    using (var client = new TcpClient())
    {
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = client.GetStream();
        var hello = JsonData.Object(("role", "sender"), ("name", "wire fixture"),
            ("versions", JsonData.Value(new[] { Wire.Version })), ("streamRecovery", true), ("streamRecoveryVersion", 2),
            ("audioRecoveryCommitRevision", StreamRecovery.AudioCommitRevision), ("sessionTelemetry", null));
        await Wire.WriteAsync(stream, RedrainCast.Receive.Core.Packet.Control(PacketType.Hello, 0, hello), token, Wire.Version);
        Require((await Wire.ReadAsync(stream, token, version: Wire.Version)).Type == PacketType.Reject,
            "malformed capability not rejected");
    }

    using (var client = new TcpClient())
    {
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = client.GetStream();
        var hello = JsonData.Object(("role", "sender"), ("name", "wire fixture"),
            ("versions", JsonData.Value(new[] { Wire.Version })), ("streamRecovery", true), ("streamRecoveryVersion", 2),
            ("audioRecoveryCommitRevision", StreamRecovery.AudioCommitRevision), ("sessionTelemetry", SessionTelemetryV2.Capability()));
        await Wire.WriteAsync(stream, RedrainCast.Receive.Core.Packet.Control(PacketType.Hello, 0, hello), token, Wire.Version);
        var ack = await Wire.ReadAsync(stream, token, version: Wire.Version);
        Require(ack.Type == PacketType.Hello && !ack.Object().TryGetProperty("sessionTelemetry", out _),
            "receiver did not decline offered capability");
        var request = JsonData.Object(("sessionTelemetry", SessionTelemetryV2.Capability()));
        await Wire.WriteAsync(stream, RedrainCast.Receive.Core.Packet.Control(PacketType.SessionRequest, 1, request), token, Wire.Version);
        var rejection = await Wire.ReadAsync(stream, token, version: Wire.Version);
        Require(rejection.Type == PacketType.Reject && rejection.Object().GetProperty("code").GetString() == "UNSUPPORTED_CONFIG",
            "unsolicited selection was not rejected");
    }
    await receiver.Send("""{"id":"cancel-fixture","command":"cancel"}""");
    CheckResult(await receiver.Next(e => Is(e, "result"), token), "cancelled", "incomplete", "complete");
    await receiver.Wait(token, expectedExit: 1);
    CheckReceiverFence(receiver);
    var groups = receiver.Events.Where(e => Is(e, "directReceiverHandshake"))
        .GroupBy(e => e.GetProperty("connectionOrdinal").GetInt64()).OrderBy(group => group.Key).ToArray();
    Require(groups.Length == 5 && groups.All(group => group.Key > 0), "fixture connection grouping");
    foreach (var (index, outcome) in new[] { (0, "absent"), (1, "unsupportedVersion"), (2, "unsupportedParameters") })
    {
        var observed = groups[index].Single(e => ReceiverStage(e, "helloOffer", "validated"));
        CheckReceiverTuple(observed, "senderToReceiver", "receivedValidated", "hello", "valid", "none");
        var capability = observed.GetProperty("capability");
        CheckReceiverCapability(capability, outcome, null);
        if (outcome == "unsupportedVersion")
            Require(capability.GetProperty("version").GetProperty("value").GetInt32() == 3 &&
                capability.GetProperty("intervalMs").GetProperty("state").GetString() == "unobserved" &&
                capability.GetProperty("maxBatchBytes").GetProperty("state").GetString() == "unobserved",
                "unsupported-version fields were invented");
        if (outcome == "unsupportedParameters")
            Require(capability.GetProperty("intervalMs").GetProperty("value").GetInt32() == 2000,
                "unsupported parameters were not preserved");
    }
    foreach (var (index, stage, issue) in new[] { (3, "helloOffer", "otherProtocolRejection"), (4, "sessionRequest", "unnegotiated") })
    {
        var invalid = groups[index].Single(e => ReceiverStage(e, stage, "validated"));
        CheckReceiverTuple(invalid, "senderToReceiver", "receivedValidated",
            stage == "helloOffer" ? "hello" : "sessionRequest", "invalid", issue);
        Require(invalid.GetProperty("capability").ValueKind == JsonValueKind.Null, "invalid projection leaked capability");
        var reject = groups[index].Single(e => ReceiverStage(e, "terminal", "writeCompleted"));
        CheckReceiverTuple(reject, "receiverToSender", "localGeneratedValidated", "reject", "valid", "none");
        Require(reject.GetProperty("capability").ValueKind == JsonValueKind.Null, "reject leaked payload");
    }
    Require(!receiver.Events.Any(e => Is(e, "telemetryHandshake")), "direct fixture used proxy evidence");
    Require(!receiver.Events.Any(e => Is(e, "open") || Is(e, "telemetryBatch")),
        "unaccepted fixture opened playback or published telemetry");
}

static async Task VerifyTelemetryRoundtrip(string dll, string scenario, CancellationToken token, bool observeIntake = false)
{
    await using var receiver = new Child(dll, "receiver", "telemetry-run", scenario);
    var ready = await receiver.Next(e => Is(e, "ready"), token);
    CheckRuntime(receiver, ready);
    var senderScenario = scenario == "telemetry-fallback" ? "telemetry-supported" : scenario;
    var senderArgs = new[] { "sender", ready.GetProperty("port").GetInt32().ToString(), "telemetry-run", senderScenario };
    await using var sender = new Child(dll, observeIntake ? senderArgs.Append("--observe-intake").ToArray() : senderArgs);
    var senderReady = await sender.Next(e => Is(e, "ready"), token);
    CheckRuntime(sender, senderReady);
    Require(senderReady.GetProperty("telemetryWorkerEnabled").GetBoolean(), "telemetry worker not enabled");
    await sender.Next(e => Is(e, "sessionAccepted"), token);
    var opened = await receiver.Find(e => Is(e, "open"), token);
    Require(opened.GetProperty("audioCodec").GetString() == "raw", "modeled PCM source negotiated a different audio codec");
    await receiver.Next(e => Packet(e, 1, 1), token);
    await receiver.Find(e => Packet(e, 2, 1), token);
    await sender.Send("""{"id":"stop-sender","command":"stop"}""");
    CheckResult(await sender.Next(e => Is(e, "result"), token), "pass", "partial", "complete");
    await sender.Wait(token);
    CheckSenderLocalIntake(sender, senderReady, observeIntake, scenario == "telemetry-supported", "telemetry-run", senderScenario);
    await receiver.Find(e => Is(e, "sessionRetired"), token);
    await receiver.Send("""{"id":"stop-receiver","command":"stop"}""");
    CheckResult(await receiver.Next(e => Is(e, "result"), token), "pass", "complete", "complete");
    await receiver.Wait(token);
    bool supported = scenario == "telemetry-supported";
    if (senderScenario == "telemetry-supported")
    {
        CheckDirectWrites(sender, true, supported);
        CheckSenderHandshake(sender, supported ? "supported" : "absent", supported ? "supported" : "absent");
    }
    if (scenario is "telemetry-supported" or "telemetry-fallback")
    {
        CheckDirectReceiver(receiver, supported);
        Require(!receiver.Events.Any(e => Is(e, "telemetryHandshake") || Is(e, "telemetryBatch") ||
            Is(e, "telemetryTerminal") || Is(e, "telemetryProxyError")), "direct receiver exposed proxy evidence");
        return;
    }
    foreach (var child in senderScenario == "telemetry-supported" ? new[] { receiver } : new[] { sender, receiver })
    {
        Require(child.Events.Where(e => Is(e, "telemetryHandshake"))
            .Select(e => e.GetProperty("stage").GetString())
            .SequenceEqual(new[] { "helloOffer", "helloAck", "sessionRequest", "sessionAccept" }),
            "Forwarded handshake evidence out of protocol order");
        foreach (var stage in new[] { "helloOffer", "helloAck", "sessionRequest", "sessionAccept" })
        {
            var handshake = child.Events.Single(e => Is(e, "telemetryHandshake") && e.GetProperty("stage").GetString() == stage);
            var expected = supported || stage == "helloOffer" &&
                (scenario is "telemetry-no-ack" or "telemetry-fallback" || ReferenceEquals(child, sender));
            Require(handshake.GetProperty("present").GetBoolean() == expected, scenario + " " + stage);
            var suppressed = ReferenceEquals(child, receiver) &&
                (scenario == "telemetry-fault-strip-offer" && stage == "helloOffer" ||
                 scenario == "telemetry-no-ack" && stage == "helloAck");
            Require(handshake.GetProperty("suppressed").GetBoolean() ==
                suppressed, "suppression evidence");
            Require(handshake.GetProperty("observation").GetString() == "forwarded" &&
                handshake.GetProperty("direction").GetString() ==
                    (stage is "helloOffer" or "sessionRequest" ? "senderToReceiver" : "receiverToSender") &&
                handshake.GetProperty("supported").GetBoolean() == expected &&
                handshake.GetProperty("fieldPresence").GetString() == (expected ? "present" : "absent") &&
                (expected ? handshake.GetProperty("fieldType").GetString() == "object" &&
                    handshake.GetProperty("capabilityVersion").GetInt32() == 2 :
                    handshake.GetProperty("fieldType").ValueKind == JsonValueKind.Null &&
                    handshake.GetProperty("capabilityVersion").ValueKind == JsonValueKind.Null) &&
                handshake.GetProperty("unsupportedReason").ValueKind == JsonValueKind.Null, "handshake evidence boundary");
        }
        var terminal = child.Events.Single(e => Is(e, "telemetryTerminal") && e.GetProperty("type").GetString() == "SessionEnd");
        Require(terminal.GetProperty("observation").GetString() == "forwarded" &&
            terminal.GetProperty("direction").GetString() == "receiverToSender", "terminal evidence boundary");
        Require(terminal.GetProperty("finalMatched").GetBoolean() == supported, "terminal final match");
        Require(!child.Events.Any(e => Is(e, "telemetryProxyError")), "proxy error");
        if (supported)
        {
            Require(child.Events.Any(e => Is(e, "telemetryBatch") && e.GetProperty("final").GetBoolean() &&
                e.GetProperty("seq").GetString() == terminal.GetProperty("finalSeq").GetString() &&
                e.GetProperty("observation").GetString() == "forwarded" &&
                e.GetProperty("direction").GetString() == "receiverToSender" &&
                e.GetProperty("version").GetInt32() == 2), "final batch");
            Require(terminal.GetProperty("cleanupSucceeded").GetBoolean(), "receiver cleanup evidence");
        }
        else Require(!child.Events.Any(e => Is(e, "telemetryBatch")) &&
            !terminal.GetProperty("finalSeqPresent").GetBoolean() &&
            !terminal.GetProperty("cleanupSucceededPresent").GetBoolean() &&
            !terminal.GetProperty("finalSkipReasonPresent").GetBoolean(), "fallback sent telemetry metadata");
    }
    foreach (var (role, child) in new[] { ("sender", sender), ("receiver", receiver) })
    {
        var wire = child.Events.Where(e => Is(e, "telemetryHandshake") ||
            Is(e, "telemetryBatch") && e.GetProperty("final").GetBoolean() ||
            Is(e, "telemetryTerminal")).Select(e => e.ToString());
        Console.WriteLine($"{scenario} {role} pid={child.Pid} exit=0 " + string.Join(" ", wire));
    }
}
static bool ReceiverStage(JsonElement item, string stage, string phase) =>
    item.GetProperty("stage").GetString() == stage && item.GetProperty("phase").GetString() == phase;

static void RequireFields(JsonElement item, params string[] names)
{
    Require(item.ValueKind == JsonValueKind.Object &&
        item.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(names.Order(StringComparer.Ordinal)), "unexpected receiver evidence fields");
}

static async Task VerifyEarlyCancellation(string dll, CancellationToken token)
{
    await using (var receiver = new Child(dll, "receiver", "early-cancel", "telemetry-supported"))
    {
        await receiver.Next(e => Is(e, "ready"), token);
        await receiver.Send("""{"id":"cancel","command":"cancel"}""");
        CheckResult(await receiver.Next(e => Is(e, "result"), token), "cancelled", "incomplete", "complete");
        await receiver.Wait(token, expectedExit: 1);
        Require(!receiver.Events.Single(e => Is(e, "directReceiverControlWriteEvidence"))
            .GetProperty("complete").GetBoolean(), "Early receiver cancellation invented complete evidence");
    }
    foreach (var observeIntake in new[] { false, true })
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var arguments = new[] { "sender", port.ToString(), "early-cancel", "telemetry-supported" };
        await using var sender = new Child(dll, observeIntake ? arguments.Append("--observe-intake").ToArray() : arguments);
        await sender.Next(e => Is(e, "ready"), token);
        using var control = await listener.AcceptTcpClientAsync(token);
        var offer = await Wire.ReadAsync(control.GetStream(), token, version: Wire.Version);
        Require(offer.Type == PacketType.Hello, "Missing initial HELLO");
        await sender.Send("""{"id":"cancel","command":"cancel"}""");
        var result = await sender.Next(e => Is(e, "result"), token);
        Require(result.GetProperty("status").GetString() == "cancelled" &&
            result.GetProperty("completeness").GetString() == "incomplete", result.ToString());
        await sender.Wait(token, expectedExit: 1);
        Require(!sender.Events.Single(e => Is(e, "directSenderHandshakeEvidence"))
            .GetProperty("complete").GetBoolean(), "Early sender cancellation invented complete handshake");
        if (observeIntake)
        {
            var evidence = sender.Events.Single(e => Is(e, "directSenderLocalIntakeEvidence"));
            Require(!evidence.GetProperty("complete").GetBoolean() &&
                evidence.GetProperty("connectionOrdinal").ValueKind == JsonValueKind.Null &&
                !evidence.GetProperty("readerSettlementSucceeded").GetBoolean(),
                "Unstarted reader invented intake evidence");
        }
    }
    await using var activeReceiver = new Child(dll, "receiver", "active-cancel", "telemetry-supported");
    var ready = await activeReceiver.Next(e => Is(e, "ready"), token);
    await using var activeSender = new Child(dll, "sender", ready.GetProperty("port").GetInt32().ToString(),
        "active-cancel", "telemetry-supported", "--observe-intake");
    await activeSender.Next(e => Is(e, "sessionAccepted"), token);
    await activeReceiver.Next(e => Packet(e, 1, 1), token);
    await activeSender.Send("""{"id":"cancel","command":"cancel"}""");
    CheckResult(await activeSender.Next(e => Is(e, "result"), token), "cancelled", "incomplete", "complete");
    await activeSender.Wait(token, expectedExit: 1);
    var intake = activeSender.Events.Single(e => Is(e, "directSenderLocalIntakeEvidence"));
    Require(!intake.GetProperty("complete").GetBoolean(), "Cancellation invented complete intake evidence");
    await activeReceiver.Find(e => Is(e, "sessionRetired"), token);
    await activeReceiver.Send("""{"id":"cancel","command":"cancel"}""");
    CheckResult(await activeReceiver.Next(e => Is(e, "result"), token), "cancelled", "incomplete", "complete");
    await activeReceiver.Wait(token, expectedExit: 1);
}

static async Task VerifyProxyForwardingOrder(string dll, CancellationToken token)
{
    var proxy = Assembly.LoadFrom(Path.GetFullPath(dll)).GetType("TelemetryProxy", throwOnError: true)!;
    var forward = proxy.GetMethod("ForwardAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
    using var gate = new SemaphoreSlim(1, 1);
    var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finishWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var events = new List<string>();
    Task Invoke(Func<Task> write, Action observe) =>
        (Task)forward.Invoke(null, new object[] { gate, write, observe, token })!;
    var first = Invoke(() => { writeStarted.SetResult(); return finishWrite.Task; }, () => events.Add("first"));
    await writeStarted.Task.WaitAsync(token);
    var second = Invoke(() => { events.Add("second-write"); return Task.CompletedTask; }, () => events.Add("second"));
    Require(events.Count == 0 && !second.IsCompleted, "Opposite direction overtook an unfinished write");
    finishWrite.SetResult();
    await Task.WhenAll(first, second).WaitAsync(token);
    Require(events.SequenceEqual(new[] { "first", "second-write", "second" }),
        "Forwarding observation did not precede the next direction");
    var observed = false;
    try { await Invoke(() => Task.FromException(new IOException("write failed")), () => observed = true); }
    catch (IOException) { }
    Require(!observed && gate.CurrentCount == 1, "Failed write emitted evidence or retained forwarding gate");
}

static void CheckReceiverFence(Child receiver)
{
    var evidence = receiver.Events.Single(e => Is(e, "directReceiverHandshakeEvidence"));
    RequireFields(evidence, "event", "schema", "runId", "scenario", "scope", "producerFence",
        "retiredAndDrained", "handshakeObservationFailed", "droppedCount", "invalidObservationCount",
        "rejectedAfterRetireCount", "countSaturated", "complete");
    Require(evidence.GetProperty("schema").GetString() == "redraincast.direct-receiver-handshake.v1" &&
        evidence.GetProperty("scope").GetString() == "receiverControlHandshake" &&
        evidence.GetProperty("producerFence").GetString() == "receiverHandshakeObservationCompletion" &&
        evidence.GetProperty("retiredAndDrained").GetBoolean() &&
        !evidence.GetProperty("handshakeObservationFailed").GetBoolean() &&
        evidence.GetProperty("droppedCount").GetString() == "0" &&
        evidence.GetProperty("invalidObservationCount").GetString() == "0" &&
        evidence.GetProperty("rejectedAfterRetireCount").GetString() == "0" &&
        !evidence.GetProperty("countSaturated").GetBoolean() && evidence.GetProperty("complete").GetBoolean(),
        "receiver handshake evidence incomplete");
}

static void VerifySenderLocalIntakeContract(string dll)
{
    var harness = Assembly.LoadFrom(Path.GetFullPath(dll)).GetType("Harness", throwOnError: true)!;
    object Call(string method, params object[] values) =>
        (harness.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException(method)).Invoke(null, values)!;
    JsonElement Json(object value) => JsonSerializer.SerializeToElement(value,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    var batch = new DirectTelemetryStatusSnapshot(2, 1, long.MaxValue, true, 0, 0, 0, 0, 0, 0, false, false);
    var status = new DirectTelemetryObservation(TelemetryEndpoint.Sender, 7, 0, DirectTelemetryStage.Status,
        DirectTelemetryDirection.Inbound, DirectTelemetryPhase.Consumed, DirectTelemetryProvenance.ReceivedValidated,
        DirectTelemetryControlType.Status, DirectTelemetryValidation.Valid, DirectTelemetryIssue.None, Status: batch);
    var absentSkip = new DirectTelemetryField<TelemetryFinalSkipReason>(DirectTelemetryFieldState.Absent,
        DirectTelemetryJsonKind.Missing, null);
    var terminal = new DirectTelemetryTerminalSnapshot(
        new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, 1),
        new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Boolean, true), absentSkip);
    var end = status with { Stage = DirectTelemetryStage.Terminal, ControlType = DirectTelemetryControlType.SessionEnd,
        Status = null, Terminal = terminal };
    var projected = Json(Call("SenderLocalIntake", status));
    RequireFields(projected, "event", "schema", "localEndpoint", "direction", "stage", "phase", "provenance",
        "controlType", "validation", "issue", "connectionOrdinal", "localAtNs", "status", "terminal");
    Require(projected.GetProperty("localEndpoint").GetString() == "sender" &&
        projected.GetProperty("phase").GetString() == "consumed" &&
        projected.GetProperty("provenance").GetString() == "receivedValidated", "Local intake relabeled as a write");
    CheckReceiverStatus(projected.GetProperty("status"));
    foreach (var type in new[] { DirectTelemetryControlType.Stop, DirectTelemetryControlType.SessionEnd, DirectTelemetryControlType.Error })
        foreach (var sequence in new[]
        {
            new DirectTelemetryField<long>(DirectTelemetryFieldState.Absent, DirectTelemetryJsonKind.Missing, null),
            new DirectTelemetryField<long>(DirectTelemetryFieldState.Null, DirectTelemetryJsonKind.Null, null),
            new DirectTelemetryField<long>(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, long.MaxValue)
        })
        {
            var value = Json(Call("SenderLocalIntake", end with { ControlType = type,
                Terminal = terminal with { FinalSequence = sequence,
                    CleanupSucceeded = new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Boolean, false) } }));
            CheckReceiverTerminal(value.GetProperty("terminal"));
            Require(value.GetProperty("terminal").GetProperty("finalSequence").GetProperty("state").GetString() ==
                (sequence.State == DirectTelemetryFieldState.Absent ? "absent" :
                    sequence.State == DirectTelemetryFieldState.Null ? "null" : "value") &&
                !value.GetProperty("terminal").GetProperty("cleanupSucceeded").GetProperty("value").GetBoolean(),
                "Local intake lost terminal presence or cleanup false");
        }
    foreach (var reason in Enum.GetValues<TelemetryFinalSkipReason>())
    {
        var value = Json(Call("SenderLocalIntake", end with { Terminal = terminal with
        {
            FinalSequence = new(DirectTelemetryFieldState.Null, DirectTelemetryJsonKind.Null, null),
            FinalSkipReason = new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, reason)
        } }));
        CheckReceiverTerminal(value.GetProperty("terminal"));
    }
    foreach (var invalid in new[]
    {
        status with { Phase = DirectTelemetryPhase.Validated }, status with { LocalEndpoint = TelemetryEndpoint.Receiver },
        status with { Status = batch with { Sequence = 0 } },
        end with { Terminal = terminal with { CleanupSucceeded = default } },
        end with { Terminal = terminal with
        {
            FinalSkipReason = new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, TelemetryFinalSkipReason.Unavailable)
        } }
    })
    {
        try { Call("SenderLocalIntake", invalid); }
        catch (TargetInvocationException error) when (error.InnerException is InvalidDataException) { continue; }
        throw new InvalidOperationException("Invalid local intake was serialized.");
    }
    bool Stages(DirectTelemetryObservation[] items, long ordinal = 7, bool selected = true) =>
        (bool)Call("SenderIntakeStagesComplete", items, ordinal, selected);
    Require(Stages(new[] { status, end }) && Stages(Array.Empty<DirectTelemetryObservation>(), selected: false),
        "Required local intake stages rejected");
    foreach (var invalid in new[]
    {
        Array.Empty<DirectTelemetryObservation>(), new[] { status }, new[] { end },
        new[] { status, status, end }, new[] { status, end, end },
        new[] { status with { Status = batch with { Sequence = 2 } }, end },
        new[] { status with { ConnectionOrdinal = 8 }, end },
        new[] { status, end with { ControlType = DirectTelemetryControlType.Stop } },
        new[] { status, end with { Terminal = terminal with
        {
            CleanupSucceeded = new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Boolean, false)
        } } }
    })
        Require(!Stages(invalid), "Missing, duplicate, gapped or failed local intake stages accepted");
    Require(!Stages(new[] { status, end }, ordinal: 8) &&
        !Stages(new[] { status, end }, selected: false), "Ordinal or declined selection invented consumption");
    var observer = new DirectTelemetryObserver();
    observer.Retire();
    var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    JsonElement Evidence(Task reader, bool sealedProducer = true, bool failed = false,
        long ordinal = 7, bool expected = true, bool integrity = true) =>
        Json(Call("SenderIntakeEvidence", observer, ordinal, reader, sealedProducer, failed, expected, integrity));
    Require(Evidence(Task.CompletedTask).GetProperty("complete").GetBoolean(), "Successful local intake fence rejected");
    foreach (var value in new[]
    {
        Evidence(pending.Task), Evidence(Task.FromException(new IOException("fixture"))),
        Evidence(Task.FromCanceled(new CancellationToken(true))), Evidence(Task.CompletedTask, sealedProducer: false),
        Evidence(Task.CompletedTask, failed: true), Evidence(Task.CompletedTask, ordinal: 0),
        Evidence(Task.CompletedTask, expected: false), Evidence(Task.CompletedTask, integrity: false)
    })
        Require(!value.GetProperty("complete").GetBoolean(), "Incomplete actual reader/seal/process evidence accepted");
    Require(Evidence(pending.Task, ordinal: 0).GetProperty("connectionOrdinal").ValueKind == JsonValueKind.Null,
        "Unstarted helper invented an ordinal");
    Require(!observer.TryWrite(status), "Retired observer accepted intake");
    Require(!Evidence(Task.CompletedTask).GetProperty("complete").GetBoolean(), "Observer loss accepted for local intake");
    observer = new DirectTelemetryObserver();
    Require(!Evidence(Task.CompletedTask).GetProperty("complete").GetBoolean(), "Live observer accepted for local intake");
    observer.Retire();
    typeof(DirectTelemetryObserver).GetField("countSaturated", BindingFlags.NonPublic | BindingFlags.Instance)!
        .SetValue(observer, 1);
    Require(!Evidence(Task.CompletedTask).GetProperty("complete").GetBoolean(), "Saturated local intake accepted");
}

static void CheckSenderLocalIntake(Child sender, JsonElement ready, bool enabled, bool selected, string run, string scenario)
{
    RequireFields(ready, "event", "runId", "scenario", "role", "modeled", "connectAddress", "protocol",
        "runtimeVersion", "processArchitecture", "runtimeDirectory", "hostfxrPath", "telemetryWorkerEnabled");
    var items = sender.Events.Where(e => Is(e, "directSenderLocalIntake")).ToArray();
    if (!enabled)
    {
        Require(items.Length == 0 && !sender.Events.Any(e => Is(e, "directSenderLocalIntakeConfiguration") ||
            Is(e, "directSenderLocalIntakeEvidence")), "Disabled legacy invocation emitted local intake records");
        return;
    }
    var config = sender.Events.Single(e => Is(e, "directSenderLocalIntakeConfiguration"));
    RequireFields(config, "event", "schema", "runId", "scenario", "enabled", "sinkBinding");
    Require(config.GetProperty("enabled").GetBoolean() &&
        config.GetProperty("sinkBinding").GetString() == "sameObserverAsControlObserver", "Incorrect intake opt-in");
    var evidence = sender.Events.Single(e => Is(e, "directSenderLocalIntakeEvidence"));
    RequireFields(evidence, "event", "schema", "runId", "scenario", "scope", "producerFence", "observerEnabled",
        "connectionOrdinal", "readerSettlementSucceeded", "producerCompleted", "failed", "retiredAndDrained",
        "droppedCount", "invalidObservationCount", "rejectedAfterRetireCount", "countSaturated", "expectedStagesComplete", "complete");
    var ordinal = evidence.GetProperty("connectionOrdinal").GetInt64();
    Require(ordinal > 0 && sender.Events.Where(e => Is(e, "directTelemetry") || Is(e, "directSenderHandshake"))
        .All(e => e.GetProperty("connectionOrdinal").GetInt64() == ordinal), "Helper ordinal not bound to handshake");
    Require(evidence.GetProperty("scope").GetString() == "senderLocalTelemetryIntake" &&
        evidence.GetProperty("producerFence").GetString() == "senderIntakeReaderSettlementAndProducerSeal",
        "Incorrect local intake scope");
    foreach (var name in new[] { "observerEnabled", "readerSettlementSucceeded", "producerCompleted",
        "retiredAndDrained", "expectedStagesComplete", "complete" })
        Require(evidence.GetProperty(name).GetBoolean(), "Incomplete local intake fence");
    Require(!evidence.GetProperty("failed").GetBoolean() && !evidence.GetProperty("countSaturated").GetBoolean() &&
        evidence.GetProperty("droppedCount").GetString() == "0" &&
        evidence.GetProperty("invalidObservationCount").GetString() == "0" &&
        evidence.GetProperty("rejectedAfterRetireCount").GetString() == "0", "Lossy/failed local intake");
    foreach (var item in items.Append(config).Append(evidence))
        Require(item.GetProperty("schema").GetString() == "redraincast.direct-sender-local-intake.v1" &&
            item.GetProperty("runId").GetString() == run && item.GetProperty("scenario").GetString() == scenario,
            "Local intake process correlation mismatch");
    CheckResult(sender.Events.Single(e => Is(e, "result")), "pass", "partial", "complete");
    if (!selected) { Require(items.Length == 0, "Fallback invented terminal consumption"); return; }
    Require(items.Length >= 2, "Missing consumed final STATUS/SESSION_END");
    foreach (var item in items)
    {
        RequireFields(item, "event", "schema", "runId", "scenario", "localEndpoint", "direction", "stage", "phase",
            "provenance", "controlType", "validation", "issue", "connectionOrdinal", "localAtNs", "status", "terminal");
        Require(item.GetProperty("localEndpoint").GetString() == "sender" &&
            item.GetProperty("direction").GetString() == "receiverToSender" && item.GetProperty("phase").GetString() == "consumed" &&
            item.GetProperty("provenance").GetString() == "receivedValidated" &&
            item.GetProperty("validation").GetString() == "valid" && item.GetProperty("issue").GetString() == "none" &&
            item.GetProperty("connectionOrdinal").GetInt64() == ordinal &&
            Regex.IsMatch(item.GetProperty("localAtNs").GetString()!, @"\A(?:0|[1-9][0-9]*)\z") &&
            long.TryParse(item.GetProperty("localAtNs").GetString(), out _), "Incorrect local consumed tuple");
    }
    for (var index = 0; index < items.Length - 1; index++)
    {
        var item = items[index];
        Require(ReceiverStage(item, "status", "consumed") && item.GetProperty("controlType").GetString() == "status" &&
            item.GetProperty("terminal").ValueKind == JsonValueKind.Null, "Unexpected local intake STATUS");
        var status = item.GetProperty("status");
        CheckReceiverStatus(status);
        Require(status.GetProperty("sequence").GetInt64() == index + 1L &&
            status.GetProperty("final").GetBoolean() == (index == items.Length - 2), "Missing/gapped consumed STATUS");
    }
    var last = items[^1];
    Require(ReceiverStage(last, "terminal", "consumed") && last.GetProperty("controlType").GetString() == "sessionEnd" &&
        last.GetProperty("status").ValueKind == JsonValueKind.Null, "Missing consumed SESSION_END");
    var terminal = last.GetProperty("terminal");
    CheckReceiverTerminal(terminal);
    Require(terminal.GetProperty("finalSequence").GetProperty("value").GetString() ==
        (items.Length - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) &&
        terminal.GetProperty("cleanupSucceeded").GetProperty("value").GetBoolean() &&
        terminal.GetProperty("finalSkipReason").GetProperty("state").GetString() == "absent",
        "Incomplete consumed terminal reference");
}

static async Task VerifySenderIntakeFlags(string dll, CancellationToken token)
{
    foreach (var arguments in new[]
    {
        new[] { "sender", "1", "invalid-intake", "telemetry-supported", "--unknown" },
        new[] { "sender", "1", "invalid-intake", "telemetry-no-ack", "--observe-intake" },
        new[] { "sender", "1", "invalid-intake", "telemetry-supported", "--observe-intake", "--observe-intake" },
        new[] { "receiver", "invalid-intake", "telemetry-supported", "--observe-intake" }
    })
    {
        await using var child = new Child(dll, arguments);
        CheckResult(await child.Next(e => Is(e, "result"), token), "fail", "incomplete", "complete");
        await child.Wait(token, expectedExit: 1);
        Require(!child.Events.Any(e => Is(e, "ready") || Is(e, "directSenderLocalIntakeConfiguration") ||
            Is(e, "directSenderLocalIntake") || Is(e, "directSenderLocalIntakeEvidence")),
            "Invalid intake flag started observation");
    }
}

static void VerifyReceiverControlContract(string dll)
{
    var harness = Assembly.LoadFrom(Path.GetFullPath(dll)).GetType("Harness", throwOnError: true)!;
    object Call(string method, params object[] values) =>
        (harness.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException(method)).Invoke(null, values)!;
    JsonElement Json(object value) => JsonSerializer.SerializeToElement(value,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    DirectTelemetryObservation Write(DirectTelemetryStage stage, DirectTelemetryControlType type,
        DirectTelemetryStatusSnapshot? status = null, DirectTelemetryTerminalSnapshot? terminal = null) =>
        new(TelemetryEndpoint.Receiver, 1, 0, stage, DirectTelemetryDirection.Outbound,
            DirectTelemetryPhase.WriteCompleted, DirectTelemetryProvenance.LocalGeneratedValidated,
            type, DirectTelemetryValidation.Valid, DirectTelemetryIssue.None, Status: status, Terminal: terminal);
    DirectTelemetryField<T> Absent<T>() where T : struct =>
        new(DirectTelemetryFieldState.Absent, DirectTelemetryJsonKind.Missing, null);
    var batch = new DirectTelemetryStatusSnapshot(2, long.MaxValue, long.MaxValue, true,
        long.MaxValue, 0, 1, 2, 64, 0, true, false);
    var status = Write(DirectTelemetryStage.Status, DirectTelemetryControlType.Status, status: batch);
    var serialized = Json(Call("ReceiverControlWrite", status));
    RequireFields(serialized, "event", "schema", "localEndpoint", "direction", "stage", "phase",
        "provenance", "controlType", "validation", "issue", "connectionOrdinal", "localAtNs", "status", "terminal");
    CheckReceiverStatus(serialized.GetProperty("status"));
    Require(serialized.GetProperty("status").GetProperty("sequence").GetInt64() == long.MaxValue &&
        serialized.GetProperty("status").GetProperty("atNs").GetInt64() == long.MaxValue,
        "STATUS int64 metadata was stringified or truncated");
    var terminal = new DirectTelemetryTerminalSnapshot(Absent<long>(),
        new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Boolean, false), Absent<TelemetryFinalSkipReason>());
    foreach (var type in new[] { DirectTelemetryControlType.Stop, DirectTelemetryControlType.SessionEnd, DirectTelemetryControlType.Error })
    {
        foreach (var sequence in new[]
        {
            Absent<long>(),
            new DirectTelemetryField<long>(DirectTelemetryFieldState.Null, DirectTelemetryJsonKind.Null, null),
            new DirectTelemetryField<long>(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, long.MaxValue)
        })
        {
            var item = Json(Call("ReceiverControlWrite", Write(DirectTelemetryStage.Terminal, type,
                terminal: terminal with { FinalSequence = sequence })));
            var end = item.GetProperty("terminal");
            CheckReceiverTerminal(end);
            Require(end.GetProperty("finalSequence").GetProperty("state").GetString() ==
                (sequence.State == DirectTelemetryFieldState.Absent ? "absent" :
                    sequence.State == DirectTelemetryFieldState.Null ? "null" : "value") &&
                !end.GetProperty("cleanupSucceeded").GetProperty("value").GetBoolean(),
                "Terminal presence or cleanup=false was lost");
            if (sequence.Value.HasValue)
                Require(end.GetProperty("finalSequence").GetProperty("value").GetString() == "9223372036854775807",
                    "Terminal finalSeq precision was lost");
        }
    }
    foreach (var reason in Enum.GetValues<TelemetryFinalSkipReason>())
    {
        var item = Json(Call("ReceiverControlWrite", Write(DirectTelemetryStage.Terminal, DirectTelemetryControlType.Stop,
            terminal: terminal with { FinalSkipReason = new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, reason) })));
        CheckReceiverTerminal(item.GetProperty("terminal"));
        Require(item.GetProperty("terminal").GetProperty("finalSkipReason").GetProperty("value").GetString() ==
            char.ToLowerInvariant(reason.ToString()[0]) + reason.ToString()[1..], "Skip reason was lost");
    }
    foreach (var invalid in new[]
    {
        status with { LocalEndpoint = TelemetryEndpoint.Sender },
        status with { Phase = DirectTelemetryPhase.ReadCompleted },
        status with { Status = batch with { CurrentRows = 65 } },
        status with { Status = batch with { Dropped = -1 } },
        Write(DirectTelemetryStage.Terminal, DirectTelemetryControlType.Reject, terminal: terminal),
        Write(DirectTelemetryStage.Terminal, DirectTelemetryControlType.Error, terminal: terminal with { CleanupSucceeded = default }),
        Write(DirectTelemetryStage.Terminal, DirectTelemetryControlType.Stop, terminal: terminal with
        {
            CleanupSucceeded = new(DirectTelemetryFieldState.Null, DirectTelemetryJsonKind.Null, null)
        }),
        Write(DirectTelemetryStage.Terminal, DirectTelemetryControlType.SessionEnd, terminal: terminal with
        {
            FinalSequence = new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, 1),
            FinalSkipReason = new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, TelemetryFinalSkipReason.Unavailable)
        })
    })
    {
        try { Call("ReceiverControlWrite", invalid); }
        catch (TargetInvocationException error) when (error.InnerException is InvalidDataException) { continue; }
        throw new InvalidOperationException("Invalid receiver projection serialized successfully.");
    }
    var supported = new DirectTelemetryCapabilitySnapshot(DirectTelemetryCapabilityOutcome.Supported,
        new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Number, 2),
        new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Number, 1000),
        new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Number, 8192),
        DirectTelemetryJsonKind.Object, null);
    DirectTelemetryObservation Setup(DirectTelemetryStage stage, DirectTelemetryPhase phase, bool selected = false)
    {
        var outbound = phase == DirectTelemetryPhase.WriteCompleted;
        var read = phase == DirectTelemetryPhase.ReadCompleted;
        return new(TelemetryEndpoint.Receiver, 1, 0, stage,
            outbound ? DirectTelemetryDirection.Outbound : DirectTelemetryDirection.Inbound, phase,
            read ? DirectTelemetryProvenance.UninspectedWire : outbound
                ? DirectTelemetryProvenance.LocalGeneratedValidated : DirectTelemetryProvenance.ReceivedValidated,
            stage is DirectTelemetryStage.HelloOffer or DirectTelemetryStage.HelloAck ? DirectTelemetryControlType.Hello :
                stage == DirectTelemetryStage.SessionRequest ? DirectTelemetryControlType.SessionRequest : DirectTelemetryControlType.SessionAccept,
            read ? DirectTelemetryValidation.Uninspected : DirectTelemetryValidation.Valid, DirectTelemetryIssue.None,
            Capability: read ? null : supported with { Selected = selected ? true : null });
    }
    var stages = new List<DirectTelemetryObservation>
    {
        Setup(DirectTelemetryStage.HelloOffer, DirectTelemetryPhase.ReadCompleted),
        Setup(DirectTelemetryStage.HelloOffer, DirectTelemetryPhase.Validated),
        Setup(DirectTelemetryStage.HelloAck, DirectTelemetryPhase.WriteCompleted),
        Setup(DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.ReadCompleted),
        Setup(DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.Validated, true),
        Setup(DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.Consumed, true),
        Setup(DirectTelemetryStage.SessionAccept, DirectTelemetryPhase.WriteCompleted, true),
        status with { Status = batch with { Sequence = 1 } },
        Write(DirectTelemetryStage.Terminal, DirectTelemetryControlType.SessionEnd, terminal: terminal with
        {
            FinalSequence = new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, 1),
            CleanupSucceeded = new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Boolean, true)
        })
    };
    Require((bool)Call("ReceiverControlStagesComplete", stages), "Complete typed producer stages rejected");
    foreach (var incomplete in new[]
    {
        stages.Skip(1).ToList(), stages.Concat(new[] { stages[^1] }).ToList(),
        stages.Take(stages.Count - 1).ToList(), stages.Where(item => item.Stage != DirectTelemetryStage.Status).ToList(),
        stages.Select(item => item.Stage == DirectTelemetryStage.Status
            ? item with { Status = batch with { Sequence = 2 } } : item).ToList(),
        stages.Select(item => item.Terminal is { } end ? item with
        {
            Terminal = end with { CleanupSucceeded = terminal.CleanupSucceeded }
        } : item).ToList(),
        new List<DirectTelemetryObservation>()
    })
        Require(!(bool)Call("ReceiverControlStagesComplete", incomplete), "Missing, duplicate or unreferenced stages accepted");
    JsonElement Evidence(DirectTelemetryObserver observer, bool joined = true, bool failed = false,
        bool expected = true, bool integrity = true) =>
        Json(Call("ReceiverControlWriteEvidence", observer, joined, failed, expected, integrity));
    var clean = new DirectTelemetryObserver();
    Require(!Evidence(clean).GetProperty("complete").GetBoolean(), "Live queue accepted as final evidence");
    clean.Retire();
    Require(Evidence(clean).GetProperty("complete").GetBoolean(), "Clean enabled evidence rejected");
    foreach (var incomplete in new[]
    {
        Evidence(clean, joined: false), Evidence(clean, failed: true),
        Evidence(clean, expected: false), Evidence(clean, integrity: false)
    })
        Require(!incomplete.GetProperty("complete").GetBoolean(), "Incomplete producer/process evidence accepted");
    typeof(DirectTelemetryObserver).GetField("countSaturated", BindingFlags.NonPublic | BindingFlags.Instance)!
        .SetValue(clean, 1);
    Require(!Evidence(clean).GetProperty("complete").GetBoolean(), "Saturated observer counters accepted");
    var lossy = new DirectTelemetryObserver();
    for (var index = 0; index < DirectTelemetryObserver.Capacity; index++) Require(lossy.TryWrite(status), "Observer fill failed");
    Require(!lossy.TryWrite(status) && !lossy.TryWrite(default), "Observer losses not recorded");
    lossy.Retire();
    Require(!lossy.TryWrite(status), "Retired observer accepted a producer");
    while (lossy.TryRead(out _)) { }
    var loss = Evidence(lossy);
    Require(!loss.GetProperty("complete").GetBoolean() && loss.GetProperty("droppedCount").GetString() == "3" &&
        loss.GetProperty("invalidObservationCount").GetString() == "1" &&
        loss.GetProperty("rejectedAfterRetireCount").GetString() == "1", "Loss accounting collapsed total and subsets");
}

static void CheckReceiverStatus(JsonElement status)
{
    RequireFields(status, "version", "sequence", "atNs", "final", "dropped", "coalesced", "omitted", "unsent",
        "currentRows", "eventsRows", "hasFirstPressure", "hasFirstFailure");
    Require(status.GetProperty("version").GetInt32() == 2 && status.GetProperty("sequence").GetInt64() > 0 &&
        status.GetProperty("atNs").GetInt64() >= 0, "Invalid STATUS metadata");
    foreach (var name in new[] { "dropped", "coalesced", "omitted", "unsent" })
        Require(status.GetProperty(name).GetInt64() >= 0, "Invalid STATUS loss counter");
    foreach (var name in new[] { "currentRows", "eventsRows" })
        Require(status.GetProperty(name).GetInt32() is >= 0 and <= 64, "Invalid STATUS row count");
    foreach (var name in new[] { "final", "hasFirstPressure", "hasFirstFailure" })
        Require(status.GetProperty(name).ValueKind is JsonValueKind.True or JsonValueKind.False, "Invalid STATUS boolean");
}

static void CheckReceiverTerminal(JsonElement terminal)
{
    RequireFields(terminal, "finalSequence", "cleanupSucceeded", "finalSkipReason");
    foreach (var name in new[] { "finalSequence", "cleanupSucceeded", "finalSkipReason" })
    {
        var field = terminal.GetProperty(name);
        RequireFields(field, "state", "kind", "value");
        var state = field.GetProperty("state").GetString();
        var kind = field.GetProperty("kind").GetString();
        var value = field.GetProperty("value");
        if (state == "absent") Require(kind == "missing" && value.ValueKind == JsonValueKind.Null, "Incorrect absence");
        else if (state == "null") Require(name == "finalSequence" && kind == "null" && value.ValueKind == JsonValueKind.Null, "Incorrect null");
        else
        {
            Require(state == "value", "Uninspected terminal field");
            if (name == "cleanupSucceeded")
                Require(kind == "boolean" && value.ValueKind is JsonValueKind.True or JsonValueKind.False, "Incorrect cleanup field");
            else if (name == "finalSequence")
                Require(kind == "string" && Regex.IsMatch(value.GetString()!, @"\A[1-9][0-9]*\z") &&
                    long.TryParse(value.GetString(), out _), "Incorrect final sequence");
            else Require(kind == "string" && value.GetString() is "preparationTimeout" or "preparationFailed" or
                "unavailable" or "writeSkipped", "Incorrect skip reason");
        }
    }
}

static void CheckReceiverControl(Child receiver, bool selected, string run, string scenario, long ordinal)
{
    CheckResult(receiver.Events.Single(e => Is(e, "result")), "pass", "complete", "complete");
    var evidence = receiver.Events.Single(e => Is(e, "directReceiverControlWriteEvidence"));
    RequireFields(evidence, "event", "schema", "runId", "scenario", "scope", "producerFence", "observerEnabled",
        "producerJoined", "retiredAndDrained", "controlWriteObservationFailed", "droppedCount", "invalidObservationCount",
        "rejectedAfterRetireCount", "countSaturated", "expectedStagesComplete", "complete");
    Require(evidence.GetProperty("schema").GetString() == "redraincast.direct-receiver-control-write.v1" &&
        evidence.GetProperty("scope").GetString() == "receiverControlWrites" &&
        evidence.GetProperty("producerFence").GetString() == "receiverControlWriteObservationCompletion" &&
        evidence.GetProperty("observerEnabled").GetBoolean() && evidence.GetProperty("producerJoined").GetBoolean() &&
        evidence.GetProperty("retiredAndDrained").GetBoolean() &&
        !evidence.GetProperty("controlWriteObservationFailed").GetBoolean() &&
        evidence.GetProperty("droppedCount").GetString() == "0" &&
        evidence.GetProperty("invalidObservationCount").GetString() == "0" &&
        evidence.GetProperty("rejectedAfterRetireCount").GetString() == "0" &&
        !evidence.GetProperty("countSaturated").GetBoolean() &&
        evidence.GetProperty("expectedStagesComplete").GetBoolean() && evidence.GetProperty("complete").GetBoolean(),
        "Receiver full control-write evidence incomplete");
    var writes = receiver.Events.Where(e => Is(e, "directReceiverControlWrite")).ToArray();
    foreach (var item in writes.Append(evidence))
        Require(item.GetProperty("runId").GetString() == run && item.GetProperty("scenario").GetString() == scenario,
            "Control-write process correlation failed");
    if (!selected) { Require(writes.Length == 0, "Unnegotiated direct telemetry"); return; }
    Require(writes.Length >= 2, "Missing direct STATUS or terminal writes");
    foreach (var item in writes)
    {
        RequireFields(item, "event", "schema", "runId", "scenario", "localEndpoint", "direction", "stage",
            "phase", "provenance", "controlType", "validation", "issue", "connectionOrdinal", "localAtNs", "status", "terminal");
        Require(item.GetProperty("schema").GetString() == "redraincast.direct-receiver-control-write.v1" &&
            item.GetProperty("localEndpoint").GetString() == "receiver" &&
            item.GetProperty("direction").GetString() == "receiverToSender" &&
            item.GetProperty("phase").GetString() == "writeCompleted" &&
            item.GetProperty("provenance").GetString() == "localGeneratedValidated" &&
            item.GetProperty("validation").GetString() == "valid" && item.GetProperty("issue").GetString() == "none" &&
            item.GetProperty("connectionOrdinal").GetInt64() == ordinal &&
            Regex.IsMatch(item.GetProperty("localAtNs").GetString()!, @"\A(?:0|[1-9][0-9]*)\z") &&
            long.TryParse(item.GetProperty("localAtNs").GetString(), out _), "Incorrect direct control-write tuple");
    }
    for (var index = 0; index < writes.Length - 1; index++)
    {
        var item = writes[index];
        Require(ReceiverStage(item, "status", "writeCompleted") && item.GetProperty("controlType").GetString() == "status" &&
            item.GetProperty("terminal").ValueKind == JsonValueKind.Null, "Unexpected STATUS tuple");
        var status = item.GetProperty("status");
        CheckReceiverStatus(status);
        Require(status.GetProperty("sequence").GetInt64() == index + 1L &&
            status.GetProperty("final").GetBoolean() == (index == writes.Length - 2), "Missing, duplicate or late STATUS");
    }
    var last = writes[^1];
    Require(ReceiverStage(last, "terminal", "writeCompleted") && last.GetProperty("controlType").GetString() == "sessionEnd" &&
        last.GetProperty("status").ValueKind == JsonValueKind.Null, "Missing actual SESSION_END write");
    var end = last.GetProperty("terminal");
    CheckReceiverTerminal(end);
    Require(end.GetProperty("finalSequence").GetProperty("value").GetString() == (writes.Length - 1).ToString() &&
        end.GetProperty("cleanupSucceeded").GetProperty("value").GetBoolean() &&
        end.GetProperty("finalSkipReason").GetProperty("state").GetString() == "absent", "Incomplete terminal reference");
}

static void CheckReceiverTuple(JsonElement item, string direction, string provenance, string type, string validation, string issue)
{
    RequireFields(item, "event", "schema", "runId", "scenario", "localEndpoint", "direction", "stage",
        "phase", "provenance", "controlType", "validation", "issue", "connectionOrdinal", "localAtNs", "capability");
    var atNs = item.GetProperty("localAtNs").GetString();
    Require(item.GetProperty("schema").GetString() == "redraincast.direct-receiver-handshake.v1" &&
        item.GetProperty("localEndpoint").GetString() == "receiver" &&
        item.GetProperty("direction").GetString() == direction && item.GetProperty("provenance").GetString() == provenance &&
        item.GetProperty("controlType").GetString() == type && item.GetProperty("validation").GetString() == validation &&
        item.GetProperty("issue").GetString() == issue && item.GetProperty("connectionOrdinal").GetInt64() > 0 &&
        atNs is not null && Regex.IsMatch(atNs, @"\A(?:0|[1-9][0-9]*)\z") && long.TryParse(atNs, out _),
        "incorrect receiver evidence tuple");
}

static void CheckReceiverCapability(JsonElement capability, string outcome, bool? selected)
{
    RequireFields(capability, "outcome", "containerKind", "selected", "version", "intervalMs", "maxBatchBytes");
    var choice = capability.GetProperty("selected");
    Require(capability.GetProperty("outcome").GetString() == outcome &&
        capability.GetProperty("containerKind").GetString() == (outcome == "absent" ? "missing" : "object") &&
        (selected is null ? choice.ValueKind == JsonValueKind.Null :
            choice.ValueKind is JsonValueKind.True or JsonValueKind.False && choice.GetBoolean() == selected.Value),
        "incorrect receiver capability outcome");
    void Field(string name, int? value)
    {
        var field = capability.GetProperty(name);
        RequireFields(field, "state", "kind", "value");
        Require(field.GetProperty("state").GetString() == (value is null ? "unobserved" : "value") &&
            field.GetProperty("kind").GetString() == (value is null ? "unobserved" : "number") &&
            (value is null ? field.GetProperty("value").ValueKind == JsonValueKind.Null :
                field.GetProperty("value").GetInt32() == value.Value), "incorrect receiver typed field");
    }
    Field("version", outcome == "absent" ? null : outcome == "unsupportedVersion" ? 3 : 2);
    Field("intervalMs", outcome is "absent" or "unsupportedVersion" ? null : outcome == "unsupportedParameters" ? 2000 : 1000);
    Field("maxBatchBytes", outcome is "absent" or "unsupportedVersion" ? null : 8192);
}

static void CheckDirectReceiver(Child receiver, bool selected, bool offer = true,
    string run = "telemetry-run", string? receiverScenario = null)
{
    CheckReceiverFence(receiver);
    var items = receiver.Events.Where(e => Is(e, "directReceiverHandshake")).ToArray();
    var stages = new[]
    {
        ("helloOffer", "readCompleted"), ("helloOffer", "validated"), ("helloAck", "writeCompleted"),
        ("sessionRequest", "readCompleted"), ("sessionRequest", "validated"), ("sessionRequest", "consumed"),
        ("sessionAccept", "writeCompleted")
    };
    Require(items.Length == stages.Length &&
        items.Select(item => (item.GetProperty("stage").GetString()!, item.GetProperty("phase").GetString()!))
            .SequenceEqual(stages), "incorrect receiver handshake stages");
    var ordinal = items[0].GetProperty("connectionOrdinal").GetInt64();
    CheckReceiverControl(receiver, selected, run,
        receiverScenario ?? (selected ? "telemetry-supported" : "telemetry-fallback"), ordinal);
    Require(items.All(item => item.GetProperty("connectionOrdinal").GetInt64() == ordinal &&
        item.GetProperty("runId").GetString() == run &&
        item.GetProperty("scenario").GetString() == (receiverScenario ?? (selected ? "telemetry-supported" : "telemetry-fallback"))),
        "receiver process or connection correlation");
    foreach (var index in new[] { 0, 3 })
    {
        CheckReceiverTuple(items[index], "senderToReceiver", "uninspectedWire",
            index == 0 ? "hello" : "sessionRequest", "uninspected", "none");
        Require(items[index].GetProperty("capability").ValueKind == JsonValueKind.Null,
            "uninspected frame had a capability");
    }
    CheckReceiverTuple(items[1], "senderToReceiver", "receivedValidated", "hello", "valid", "none");
    CheckReceiverCapability(items[1].GetProperty("capability"), offer ? "supported" : "absent", null);
    CheckReceiverTuple(items[2], "receiverToSender", "localGeneratedValidated", "hello", "valid", "none");
    CheckReceiverCapability(items[2].GetProperty("capability"), selected ? "supported" : "absent", null);
    foreach (var index in new[] { 4, 5 })
    {
        CheckReceiverTuple(items[index], "senderToReceiver", "receivedValidated", "sessionRequest", "valid", "none");
        CheckReceiverCapability(items[index].GetProperty("capability"), selected ? "supported" : "absent", selected);
    }
    CheckReceiverTuple(items[6], "receiverToSender", "localGeneratedValidated", "sessionAccept", "valid", "none");
    CheckReceiverCapability(items[6].GetProperty("capability"), selected ? "supported" : "absent", selected);
}

static void CheckSenderFence(Child sender, bool complete)
{
    var evidence = sender.Events.Single(e => Is(e, "directSenderHandshakeEvidence"));
    RequireFields(evidence, "event", "schema", "runId", "scenario", "scope", "producerFence",
        "retiredAndDrained", "droppedCount", "invalidObservationCount", "rejectedAfterRetireCount",
        "countSaturated", "complete");
    Require(evidence.GetProperty("schema").GetString() == "redraincast.direct-sender-handshake.v1" &&
        evidence.GetProperty("scope").GetString() == "senderControlHandshake" &&
        evidence.GetProperty("producerFence").GetString() == "senderRunCompleted" &&
        evidence.GetProperty("retiredAndDrained").GetBoolean() &&
        evidence.GetProperty("droppedCount").GetString() == "0" &&
        evidence.GetProperty("invalidObservationCount").GetString() == "0" &&
        evidence.GetProperty("rejectedAfterRetireCount").GetString() == "0" &&
        !evidence.GetProperty("countSaturated").GetBoolean() &&
        evidence.GetProperty("complete").GetBoolean() == complete, "sender handshake fence");
}

static void CheckSenderTuple(JsonElement item, string stage, string phase, string validation, string issue)
{
    RequireFields(item, "event", "schema", "runId", "scenario", "localEndpoint", "direction", "stage",
        "phase", "provenance", "controlType", "validation", "issue", "connectionOrdinal", "localAtNs", "capability");
    var atNs = item.GetProperty("localAtNs").GetString();
    Require(item.GetProperty("schema").GetString() == "redraincast.direct-sender-handshake.v1" &&
        item.GetProperty("localEndpoint").GetString() == "sender" &&
        item.GetProperty("direction").GetString() == "receiverToSender" &&
        item.GetProperty("stage").GetString() == stage && item.GetProperty("phase").GetString() == phase &&
        item.GetProperty("provenance").GetString() == (phase == "readCompleted" ? "uninspectedWire" : "receivedValidated") &&
        item.GetProperty("controlType").GetString() == (stage == "helloAck" ? "hello" : "sessionAccept") &&
        item.GetProperty("validation").GetString() == validation && item.GetProperty("issue").GetString() == issue &&
        item.GetProperty("connectionOrdinal").GetInt64() > 0 && atNs is not null &&
        Regex.IsMatch(atNs, @"\A(?:0|[1-9][0-9]*)\z") && long.TryParse(atNs, out _),
        "incorrect sender inbound tuple");
}

static void CheckSenderHandshake(Child sender, string ackOutcome, string acceptOutcome)
{
    CheckSenderFence(sender, true);
    var items = sender.Events.Where(e => Is(e, "directSenderHandshake")).ToArray();
    Require(items.Length == 4, "unexpected sender inbound stages");
    var ordinal = items[0].GetProperty("connectionOrdinal").GetInt64();
    var ready = sender.Events.Single(e => Is(e, "ready"));
    Require(items.All(item => item.GetProperty("connectionOrdinal").GetInt64() == ordinal &&
        item.GetProperty("runId").GetString() == ready.GetProperty("runId").GetString() &&
        item.GetProperty("scenario").GetString() == ready.GetProperty("scenario").GetString()) &&
        sender.Events.Where(e => Is(e, "directTelemetry")).All(e => e.GetProperty("connectionOrdinal").GetInt64() == ordinal),
        "sender stage correlation");
    for (var index = 0; index < items.Length; index++)
    {
        var stage = index < 2 ? "helloAck" : "sessionAccept";
        var read = index % 2 == 0;
        CheckSenderTuple(items[index], stage, read ? "readCompleted" : "validated",
            read ? "uninspected" : "valid", "none");
        var capability = items[index].GetProperty("capability");
        if (read) { Require(capability.ValueKind == JsonValueKind.Null, "read invented capability"); continue; }
        var outcome = index == 1 ? ackOutcome : acceptOutcome;
        if (outcome == "unsupportedVersion")
        {
            RequireFields(capability, "outcome", "containerKind", "selected", "version", "intervalMs", "maxBatchBytes");
            Require(capability.GetProperty("outcome").GetString() == "unsupportedVersion" &&
                capability.GetProperty("containerKind").GetString() == "object" &&
                capability.GetProperty("selected").ValueKind == JsonValueKind.Null, "unsupported sender outcome");
            foreach (var (name, state, kind) in new[] { ("version", "value", "number"),
                ("intervalMs", "null", "null"), ("maxBatchBytes", "invalid", "string") })
            {
                var field = capability.GetProperty(name);
                RequireFields(field, "state", "kind", "value");
                Require(field.GetProperty("state").GetString() == state && field.GetProperty("kind").GetString() == kind &&
                    (name == "version" ? field.GetProperty("value").GetInt32() == 3 :
                        field.GetProperty("value").ValueKind == JsonValueKind.Null), "sender unsupported field truth");
            }
        }
        else CheckReceiverCapability(capability, outcome,
            index == 1 || outcome == "unsupportedParameters" ? null : outcome == "supported");
    }
}

static void CheckInvalidSenderHandshake(Child sender, string stage)
{
    CheckSenderFence(sender, false);
    var items = sender.Events.Where(e => Is(e, "directSenderHandshake") &&
        e.GetProperty("stage").GetString() == stage).ToArray();
    Require(items.Length == 2, "invalid sender stage count");
    CheckSenderTuple(items[0], stage, "readCompleted", "uninspected", "none");
    CheckSenderTuple(items[1], stage, "validated", "invalid", "otherProtocolRejection");
    Require(items.All(item => item.GetProperty("capability").ValueKind == JsonValueKind.Null &&
        item.GetProperty("connectionOrdinal").GetInt64() == items[0].GetProperty("connectionOrdinal").GetInt64()),
        "invalid sender payload or ordinal");
}

static void CheckDirectWrites(Child sender, bool helloPresent, bool requestPresent)
{
    var evidence = sender.Events.Single(e => Is(e, "directTelemetryEvidence"));
    Require(evidence.GetProperty("scope").GetString() == "senderControlWrites" &&
        evidence.GetProperty("producerFence").GetString() == "senderRunCompleted" &&
        evidence.GetProperty("retiredAndDrained").GetBoolean() &&
        evidence.GetProperty("complete").GetBoolean() &&
        evidence.GetProperty("droppedCount").GetString() == "0" &&
        evidence.GetProperty("invalidObservationCount").GetString() == "0" &&
        evidence.GetProperty("rejectedAfterRetireCount").GetString() == "0" &&
        !evidence.GetProperty("countSaturated").GetBoolean(), "direct evidence incomplete");
    long? ordinal = null;
    foreach (var (stage, present) in new[] { ("helloOffer", helloPresent), ("sessionRequest", requestPresent) })
    {
        var item = sender.Events.Single(e => Is(e, "directTelemetry") && e.GetProperty("stage").GetString() == stage);
        var connection = item.GetProperty("connectionOrdinal").GetInt64();
        Require(connection > 0 && (ordinal is null || ordinal == connection), "direct connection correlation");
        ordinal = connection;
        Require(item.GetProperty("direction").GetString() == "senderToReceiver" &&
            item.GetProperty("phase").GetString() == "writeCompleted" &&
            item.GetProperty("provenance").GetString() == "localGeneratedValidated" &&
            item.GetProperty("fieldPresence").GetString() == (present ? "present" : "absent") &&
            item.GetProperty("fieldType").GetString() == (present ? "object" : "missing") &&
            item.GetProperty("outcome").GetString() == (present ? "supported" : "absent") &&
            Regex.IsMatch(item.GetProperty("localAtNs").GetString()!, @"\A(?:0|[1-9][0-9]*)\z"),
            "direct write evidence");
        Require(stage == "helloOffer" ? item.GetProperty("selected").ValueKind == JsonValueKind.Null :
            item.GetProperty("selected").GetBoolean() == present, "direct selection evidence");
        if (present)
            Require(item.GetProperty("versionState").GetString() == "value" && item.GetProperty("version").GetInt32() == 2 &&
                item.GetProperty("intervalMsState").GetString() == "value" && item.GetProperty("intervalMs").GetInt32() == 1000 &&
                item.GetProperty("maxBatchBytesState").GetString() == "value" && item.GetProperty("maxBatchBytes").GetInt32() == 8192,
                "direct capability values");
        else Require(item.GetProperty("versionState").GetString() == "unobserved" &&
            item.GetProperty("intervalMsState").GetString() == "unobserved" &&
            item.GetProperty("maxBatchBytesState").GetString() == "unobserved" &&
            item.GetProperty("version").ValueKind == JsonValueKind.Null &&
            item.GetProperty("intervalMs").ValueKind == JsonValueKind.Null &&
            item.GetProperty("maxBatchBytes").ValueKind == JsonValueKind.Null, "absent capability values");
    }
}
static async Task VerifyRotationHello(int port, bool? offer, CancellationToken token)
{
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, port, token);
    var body = JsonData.Object(("role", "sender"), ("name", "rotation-test"),
        ("versions", JsonData.Value(new[] { Wire.Version })), ("streamRecovery", true), ("streamRecoveryVersion", 2),
        ("audioRecoveryCommitRevision", StreamRecovery.AudioCommitRevision),
        ("videoClockVersion", 1));
    if (offer is { } offered) body["videoRotation"] = offered;
    await Wire.WriteAsync(client.GetStream(), RedrainCast.Receive.Core.Packet.Control(PacketType.Hello, 0, body), token, Wire.Version);
    var response = await Wire.ReadAsync(client.GetStream(), token, version: Wire.Version);
    Require(response.Type == PacketType.Hello, "expected HELLO ACK");
    var hasRotation = response.Object().TryGetProperty("videoRotation", out var rotation);
    Require(offer == true ? hasRotation && rotation.ValueKind == JsonValueKind.True : !hasRotation,
        "incorrect modeled rotation negotiation");
}
static int Track(JsonElement e) => e.TryGetProperty("track", out var track) ? track.GetInt32() : 0;
static bool Packet(JsonElement e, int track, int generation) => Is(e, "packet") && Track(e) == track && e.GetProperty("generation").GetInt32() == generation;
static int Incarnation(JsonElement e) => e.GetProperty("incarnation").GetInt32();
static bool Recovery(JsonElement e, int track, int generation) => Is(e, "recoveryComplete") && Track(e) == track && e.GetProperty("generation").GetInt32() == generation;
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
static void CheckResult(JsonElement result, string status, string completeness, string cleanup)
{
    Require(result.GetProperty("status").GetString() == status && result.GetProperty("completeness").GetString() == completeness &&
        result.GetProperty("cleanup").GetString() == cleanup, result.ToString());
}

internal sealed class Child : IAsyncDisposable
{
    private readonly Process process;
    private readonly Channel<JsonElement> events = Channel.CreateUnbounded<JsonElement>();
    private readonly Task reader;
    private readonly Task<string> stderr;
    public ConcurrentQueue<JsonElement> Events { get; } = new();
    public int Pid => process.Id;
    public Child(string dll, params string[] arguments) : this(dll, false, arguments) { }
    public Child(string dll, bool forceMissingHostfxr, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false) };
        if (forceMissingHostfxr) start.Environment["REDRAINCAST_TEST_FORCE_HOSTFXR_UNAVAILABLE"] = "1";
        else start.Environment.Remove("REDRAINCAST_TEST_FORCE_HOSTFXR_UNAVAILABLE");
        start.ArgumentList.Add(dll);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start harness");
        reader = Read();
        stderr = process.StandardError.ReadToEndAsync();
    }
    private async Task Read()
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (Encoding.UTF8.GetByteCount(line) > 4096) throw new InvalidDataException("Oversized NDJSON event");
                using var document = JsonDocument.Parse(line);
                var item = document.RootElement.Clone();
                Events.Enqueue(item);
                await events.Writer.WriteAsync(item);
            }
            events.Writer.TryComplete();
        }
        catch (Exception error) { events.Writer.TryComplete(error); throw; }
    }
    public Task Send(string line) => process.StandardInput.WriteLineAsync(line);
    public void CloseInput() => process.StandardInput.Close();
    public async Task<JsonElement> Next(Func<JsonElement, bool> predicate, CancellationToken token)
    {
        while (await events.Reader.WaitToReadAsync(token))
            while (events.Reader.TryRead(out var item))
            {
                if (predicate(item)) return item;
                if (item.TryGetProperty("event", out var kind) && kind.GetString() == "result")
                    throw new InvalidOperationException("Harness ended unexpectedly: " + item);
            }
        throw new EndOfStreamException("Harness exited early: " + await stderr.WaitAsync(token));
    }
    public async Task<JsonElement> FindSource(JsonElement packet, CancellationToken token)
    {
        bool Match(JsonElement item) => item.TryGetProperty("event", out var kind) && kind.GetString() == "source" &&
            item.GetProperty("track").GetInt32() == packet.GetProperty("track").GetInt32() &&
            item.GetProperty("ptsUs").GetString() == packet.GetProperty("ptsUs").GetString();
        return await Find(Match, token);
    }
    public async Task<JsonElement> Find(Func<JsonElement, bool> predicate, CancellationToken token)
    {
        var existing = Events.FirstOrDefault(predicate);
        return existing.ValueKind == JsonValueKind.Undefined ? await Next(predicate, token) : existing;
    }
    public async Task Wait(CancellationToken token, int expectedExit = 0)
    {
        await process.WaitForExitAsync(token);
        await reader;
        if (process.ExitCode != expectedExit) throw new InvalidOperationException("Harness exited " + process.ExitCode + ": " + await stderr.WaitAsync(token));
        if (Events.Count(e => e.TryGetProperty("event", out var kind) && kind.GetString() == "result") != 1)
            throw new InvalidOperationException("Expected exactly one terminal result.");
    }
    public async Task Kill(CancellationToken token)
    {
        process.Kill(true);
        await process.WaitForExitAsync(token);
        await reader;
        if (process.ExitCode == 0) throw new InvalidOperationException("Killed process unexpectedly succeeded");
    }
    public async ValueTask DisposeAsync()
    {
        if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
        await reader;
        process.Dispose();
    }
}
