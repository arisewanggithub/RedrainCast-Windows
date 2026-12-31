using System.Text.Json.Nodes;
using JsonObject = RedrainCast.Receive.Core.JsonObject;
using RedrainCast.Protocol;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using RedrainCast.Core;
using RedrainCast.Receive.Core;
using RedrainCast.Send.Media;
using ReceiverWire = RedrainCast.Receive.Core.Wire;

namespace RedrainCast.App;

public sealed partial class MainWindow
{
    internal async Task RunRotationSelfTestAsync(string reportFile)
    {
        string? failure = null;
        var observed = new List<JsonNode>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var control = new TcpClient { NoDelay = true };
        using var videoPeer = new TcpClient { NoDelay = true };
        const long session = 73;
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        var wasOnTop = presenter?.IsAlwaysOnTop;
        try
        {
            if (presenter is not null) presenter.IsAlwaysOnTop = true;
            var server = receiver ?? throw new IOException("Rotation test listener is unavailable.");
            var frames = new List<RedrainCast.Send.Core.EncodedVideo>();
            await Task.Run(() => MediaDiagnostics.SelfTestAsync(timeout.Token, frameCount: 12, observeOutput: frames.Add));
            var firstKey = frames.FindIndex(frame =>
                RedrainCast.Send.Core.VideoBitstream.IsKeyFrame("h264", frame.Data, frame.Configuration));
            if (firstKey < 0 || frames.Count - firstKey < 5)
                throw new IOException("Rotation test requires a hardware keyframe followed by four encoded frames.");
            frames = frames.Skip(firstKey).Take(5).ToList();
            await control.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
            await ReceiverWire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Hello, 0,
                JsonData.Object(("role", "sender"), ("versions", JsonData.Value(new[] { 4 })),
                    ("name", "Synthetic Android rotation"), ("videoRotation", true),
                    ("uncappedFps", true), ("streamRecovery", true),
                    ("streamRecoveryVersion", StreamRecovery.Version), ("videoClockVersion", TrackNegotiation.Version),
                    ("audioRecoveryCommitRevision", StreamRecovery.AudioCommitRevision),
                    ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue))), timeout.Token);
            var hello = await ReadControlAsync(PacketType.Hello);
            if (!JsonObject.Boolean(hello.Object(), "videoRotation") ||
                !StreamRecovery.Negotiated(hello.Object(), acknowledgement: true) ||
                !TrackNegotiation.Capability(hello.Object(), "videoClockVersion", offered: true, acknowledgement: true))
                throw new IOException("GPU rotation and independent recovery were not negotiated.");
            var settings = new RedrainCast.Send.Core.CaptureSettings(MaxSize: 640, MaxFps: 30);
            var options = settings.SelectReceiverOptions(ReceiverOptionProtocol.Capabilities(hello.Object()));
            await ReceiverWire.WriteAsync(control.GetStream(), Packet.Control(PacketType.SessionRequest, session,
                settings.Request("Synthetic hardware H.264", options)), timeout.Token);
            var accepted = await ReadControlAsync(PacketType.SessionAccept);
            ReceiverOptionProtocol.RequireAcknowledgement(accepted.Object(), options);
            var token = JsonObject.Text(accepted.Object(), "mediaToken", 64);
            await videoPeer.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
            await ReceiverWire.WriteAsync(videoPeer.GetStream(), Packet.Control(PacketType.Hello, session,
                JsonData.Object(("role", "media"), ("channel", "video"), ("token", token), ("incarnation", 1))), timeout.Token);
            var laneAcknowledgement = await ReceiverWire.ReadAsync(videoPeer.GetStream(), timeout.Token);
            if (laneAcknowledgement.Type != PacketType.Hello || laneAcknowledgement.Session != session ||
                JsonObject.Text(laneAcknowledgement.Object(), "channel", 16) != "video" ||
                JsonObject.Number(laneAcknowledgement.Object(), "incarnation") != 1)
                throw new IOException("Rotation test media lane did not acknowledge its incarnation.");
            foreach (var generation in new[] { 1u, 2u })
            {
                var offset = (generation - 1) * (frames[^1].PtsUs - frames[0].PtsUs + 33_333);
                await ReceiverWire.WriteAsync(videoPeer.GetStream(), new(PacketType.StreamConfig, session, 1, generation, -1, 0,
                    JsonData.Bytes(JsonData.Object(("codec", "h264"), ("width", 640), ("height", 360),
                        ("csd", JsonData.Value(new[] { Convert.ToBase64String(frames[0].Configuration) })),
                        ("incarnation", 1)))), timeout.Token);
                var ready = await ReadControlAsync(PacketType.StreamReady);
                if (ready.Session != session || ready.Track != 1 || ready.Generation != generation ||
                    !JsonObject.Boolean(ready.Object(), "ok") || JsonObject.Number(ready.Object(), "incarnation") != 1)
                    throw new IOException("Rotation test readiness did not match its lane incarnation/source generation.");
                var index = 0;
                foreach (var turns in new[] { 0, 1, 2, 3, 0 })
                {
                    var frame = frames[index++];
                    var key = RedrainCast.Send.Core.VideoBitstream.IsKeyFrame("h264", frame.Data, frame.Configuration);
                    var pts = checked(frame.PtsUs + offset);
                    await ReceiverWire.WriteAsync(videoPeer.GetStream(), new(PacketType.VideoFrame, session, 1, generation,
                        pts, (key ? 1u : 0u) | (uint)turns << 1, frame.Data), timeout.Token);
                    while (video.LastPresentedPtsUs != pts || video.LastPresentedRotationDegrees != turns * 90 ||
                           !video.IsPlaying)
                    {
                        if (Problem.IsOpen) throw new IOException(Problem.Message);
                        await Task.Delay(20, timeout.Token);
                    }
                    observed.Add(JsonData.Object(("generation", generation), ("rotation", turns * 90), ("PtsUs", pts), ("key", key), ("presented", video.PresentedFrames)));
                }
                foreach (var state in new[] { StreamRecovery.Key, StreamRecovery.Complete })
                {
                    var proof = await ReadControlAsync(PacketType.Status);
                    var body = proof.Object();
                    if (proof.Session != session || JsonObject.Text(body, "state") != state ||
                        JsonObject.Number(body, "track") != 1 || JsonObject.Number(body, "incarnation") != 1 ||
                        StreamRecovery.Generation(body) != generation ||
                        StreamRecovery.Timestamp(body, "keyPtsUs") != frames[0].PtsUs + offset)
                        throw new IOException("Rotation test recovery proof did not match the presented key and lane.");
                }
            }
            if (HomePage.Visibility != Visibility.Collapsed || video.HardwareSurfaceCount < 1 ||
                AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen)
                throw new IOException("Rotated pictures were not presented as real hardware fullscreen video.");
            await ReceiverWire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Stop, session, JsonData.Object(("reason", "test"))), timeout.Token);
            var ended = await ReadControlAsync(PacketType.SessionEnd);
            if (ended.Session != session || JsonObject.Text(ended.Object(), "reason", 1024) != "test" ||
                await videoPeer.GetStream().ReadAsync(new byte[1], timeout.Token) != 0)
                throw new IOException("Rotation test Stop was not acknowledged with its media lane retired.");
            while (roles.Role != CastRole.Idle || video.IsAttached || ReadinessTitle.Text != L("Ready"))
                await Task.Delay(20, timeout.Token);
        }
        catch (Exception error) { failure = error.ToString(); }
        finally
        {
            if (receiver is not null) await receiver.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (presenter is not null && wasOnTop is { } original) presenter.IsAlwaysOnTop = original;
        }
        await File.WriteAllTextAsync(reportFile, JsonData.Text(JsonData.Object(
            ("passed", failure is null && observed.Count == 10), ("failure", failure), ("observed", JsonData.Value(observed)), ("diagnostics", JsonData.Value(diagnostics)),
            ("syntheticOnly", true), ("loopbackOnly", true), ("physicalAndroidTested", false),
            ("ready", ReadinessTitle.Text == L("Ready")), ("detached", !video.IsAttached)), indented: true));

        async Task<Packet> ReadControlAsync(PacketType expected)
        {
            while (true)
            {
                var packet = await ReceiverWire.ReadAsync(control.GetStream(), timeout.Token);
                if (packet.Type == PacketType.Ping)
                {
                    await ReceiverWire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Pong, packet.Session,
                        JsonData.Object(("nonce", JsonObject.Number(packet.Object(), "nonce")))), timeout.Token);
                    continue;
                }
                if (packet.Type != expected) throw new IOException($"Expected {expected}; received {packet.Type}: {packet.Object()}");
                return packet;
            }
        }
    }
}
