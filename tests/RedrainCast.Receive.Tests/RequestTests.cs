using System.Text;
using System.Text.Json;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class RequestTests
{
    internal static object Settings(bool audio = true, string audioCodec = "raw", object? transport = null)
    {
        var settings = JsonSerializer.SerializeToNode(new
        {
            video = Video(), receiverOrientation = "auto",
            audio = new { enabled = audio, codec = audioCodec, encoder = "", bitrate = 192000, source = "output", codecOptions = "" }
        })!.AsObject();
        settings["receiverOptions"] = RedrainCast.Protocol.ReceiverOptionProtocol.WireValue(new(false, 250, audio ? 250 : null));
        if (audio) settings["videoClock"] = RedrainCast.Protocol.TrackNegotiation.IndependentVideoClock;
        if (transport is not null) settings["mediaTransport"] = JsonSerializer.SerializeToNode(transport);
        return settings;
    }

    private static object Video() => new
    {
        codec = "h264", encoder = "", bitrate = 8000000, maxSize = 1920, maxFps = 60,
        displayId = 0, orientation = "0", crop = (object?)null, codecOptions = ""
    };

    internal static CastRequest Request(bool audio = true, string codec = "raw") =>
        Parse(JsonObject.Parse(JsonSerializer.SerializeToUtf8Bytes(Settings(audio, codec))));

    internal static CastRequest Parse(JsonElement root) =>
        CastRequest.Parse(root, RedrainCast.Protocol.ReceiverOptionCapabilities.Implemented, independentVideoClock: true);

    [Theory]
    [InlineData("h264")]
    [InlineData("h265")]
    [InlineData("av1")]
    public void RecognizesSenderVideoCodecs(string codec)
    {
        var bytes = JsonSerializer.Serialize(Settings()).Replace("\"h264\"", $"\"{codec}\"", StringComparison.Ordinal);
        var request = Parse(JsonObject.Parse(Encoding.UTF8.GetBytes(bytes)));
        Assert.Equal(codec, request.VideoCodec);
        Assert.Equal(new[] { 1u, 2u }, request.Tracks);
    }

    [Theory]
    [InlineData("\"maxFps\":60", "\"maxFps\":60,\"maxFps\":0")]
    [InlineData("\"maxFps\":60", "\"maxFps\":null")]
    [InlineData("\"maxFps\":60", "\"maxFps\":false")]
    [InlineData("\"maxFps\":60", "\"maxFps\":1e2")]
    [InlineData("\"maxFps\":60", "\"maxFps\":0.0")]
    [InlineData("\"maxFps\":60", "\"maxFps\":\"0\"")]
    [InlineData("\"maxFps\":60", "\"maxFps\":-1")]
    [InlineData("\"maxFps\":60", "\"maxFps\":241")]
    [InlineData("\"maxFps\":60", "\"maxFps\":2147483647")]
    [InlineData("\"maxFps\":60", "\"maxFps\":2147483648")]
    [InlineData("\"maxFps\":60", "\"maxFps\":120.0")]
    [InlineData("\"maxFps\":60", "\"maxFps\":\"120\"")]
    [InlineData("\"bitrate\":8000000", "\"bitrate\":0")]
    [InlineData("\"maxSize\":1920", "\"maxSize\":16385")]
    [InlineData("\"displayId\":0", "\"displayId\":-1")]
    [InlineData("\"orientation\":\"0\"", "\"orientation\":\"auto\"")]
    [InlineData("\"receiverOrientation\":\"auto\"", "\"receiverOrientation\":null")]
    [InlineData("\"receiverOrientation\":\"auto\"", "\"receiverOrientation\":\"Auto\"")]
    [InlineData("\"crop\":null", "\"crop\":{}")]
    [InlineData("\"enabled\":true", "\"enabled\":\"true\"")]
    [InlineData("\"codec\":\"raw\"", "\"codec\":\"pcm\"")]
    public void InvalidSettingsAreRejected(string oldText, string newText)
    {
        var text = JsonSerializer.Serialize(Settings()).Replace(oldText, newText, StringComparison.Ordinal);
        Assert.Throws<ProtocolException>(() =>
            Parse(JsonObject.Parse(Encoding.UTF8.GetBytes(text))));
    }

    [Fact]
    public void OptionalOrientationAndUnknownIdentityFieldsRemainCompatible()
    {
        var text = JsonSerializer.Serialize(Settings(false)).Replace("\"receiverOrientation\":\"auto\",", "", StringComparison.Ordinal);
        var request = Parse(JsonObject.Parse(Encoding.UTF8.GetBytes(text)));
        Assert.Equal("auto", request.ReceiverOrientation);
        Assert.Null(request.AudioCodec);
        Assert.Single(request.Tracks);
    }

    [Theory]
    [InlineData("auto", PresentationOrientation.Auto)]
    [InlineData("landscape", PresentationOrientation.Landscape)]
    [InlineData("portrait", PresentationOrientation.Portrait)]
    public void SenderOrientationIsAcceptedForPlayback(string orientation, PresentationOrientation expected)
    {
        var settings = JsonSerializer.SerializeToNode(Settings(false))!;
        settings["receiverOrientation"] = orientation;
        var request = Parse(JsonObject.Parse(JsonSerializer.SerializeToUtf8Bytes(settings)));
        Assert.Equal(expected, request.Presentation);
        Assert.Equal(60, request.VideoProcessingFramesPerSecond);
    }

    [Theory]
    [InlineData("auto", false, false, false)]
    [InlineData("portrait", false, false, true)]
    [InlineData("landscape", false, false, true)]
    [InlineData("portrait", false, true, false)]
    [InlineData("landscape", true, false, false)]
    public void ForcedSdrOrientationRequiresHardwareRotation(
        string orientation, bool hdr, bool supportsSdrRotation, bool reject)
    {
        var request = new CastRequest("h265", null, 60, orientation, VideoColor: new(hdr));
        if (reject)
        {
            var error = Assert.Throws<ProtocolException>(() => request.ValidatePresentation(supportsSdrRotation));
            Assert.Equal("UNSUPPORTED_CONFIG", error.Code);
            Assert.Contains("Select Automatic", error.Message);
        }
        else request.ValidatePresentation(supportsSdrRotation);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"kind\":\"external\",\"url\":\"udp://127.0.0.1:1234\"}")]
    [InlineData("{\"kind\":\"tcp\"}")]
    [InlineData("\"tcp\"")]
    [InlineData("[]")]
    [InlineData("false")]
    [InlineData("1")]
    public void TransportOverridesAreRejectedWithoutFallback(string value)
    {
        var root = JsonSerializer.SerializeToElement(Settings()).EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value);
        using var transport = JsonDocument.Parse(value);
        root["mediaTransport"] = transport.RootElement;
        var error = Assert.Throws<ProtocolException>(() =>
            Parse(JsonObject.Parse(JsonSerializer.SerializeToUtf8Bytes(root))));
        Assert.Equal("UNSUPPORTED_CONFIG", error.Code);
    }
}
