using System.Text;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class ReceiverLiveDiagnosticProtocolTests
{
    private const string Run = "0123456789abcdef0123456789abcdef";

    private static byte[] Request(string after = "0", string? sequence = null, int offset = 0)
        => JsonSerializer.SerializeToUtf8Bytes(new
        {
            state = "live-diagnostic-request", message = "metadata", run = Run,
            requestId = "q1", after, sequence, offset
        });

    [Fact]
    public void ParsesRecordBoundaryAndPinnedContinuation()
    {
        var boundary = ReceiverLiveDiagnosticProtocol.ParseRequest(Request());
        Assert.Equal(Run, boundary.Run);
        Assert.Equal("q1", boundary.RequestId);
        Assert.Equal(0, boundary.After);
        Assert.Null(boundary.Sequence);
        Assert.Null(boundary.SetMode);
        var continuation = ReceiverLiveDiagnosticProtocol.ParseRequest(Request("41", "42", 2048));
        Assert.Equal(41, continuation.After);
        Assert.Equal(42, continuation.Sequence);
        Assert.Equal(2048, continuation.Offset);
    }

    [Theory]
    [InlineData("01", null, 0)]
    [InlineData("-1", null, 0)]
    [InlineData("9223372036854775808", null, 0)]
    [InlineData("0", null, 1)]
    [InlineData("0", "0", 0)]
    [InlineData("42", "42", 0)]
    [InlineData("43", "42", 0)]
    [InlineData("0", "1", -1)]
    [InlineData("0", "1", 12000)]
    public void RejectsInvalidCursor(string after, string? sequence, int offset)
        => Assert.Throws<ProtocolException>(() =>
            ReceiverLiveDiagnosticProtocol.ParseRequest(Request(after, sequence, offset)));

    [Theory]
    [InlineData("\"offset\":0", "\"offset\":0.0")]
    [InlineData("\"offset\":0", "\"offset\":false")]
    [InlineData("\"after\":\"0\"", "\"after\":0")]
    [InlineData("\"requestId\":\"q1\"", "\"requestId\":\"\"")]
    [InlineData("\"requestId\":\"q1\"", "\"requestId\":\"q!\"")]
    [InlineData("\"message\":\"metadata\"", "\"message\":\"other\"")]
    [InlineData("\"offset\":0", "\"offset\":0,\"unknown\":0")]
    [InlineData("\"offset\":0", "\"offset\":0,\"offset\":0")]
    [InlineData("\"offset\":0", "\"offset\":0,\"setMode\":false")]
    public void RejectsMalformedFields(string original, string replacement)
    {
        var json = Encoding.UTF8.GetString(Request()).Replace(original, replacement, StringComparison.Ordinal);
        Assert.Throws<ProtocolException>(() =>
            ReceiverLiveDiagnosticProtocol.ParseRequest(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void BoundsRequestAndRejectsInvalidUtf8()
    {
        Assert.Throws<ProtocolException>(() =>
            ReceiverLiveDiagnosticProtocol.ParseRequest(new byte[] { 0xff }));
        var request = Request();
        var exact = request.Concat(Enumerable.Repeat((byte)' ', 2048 - request.Length)).ToArray();
        Assert.Equal("q1", ReceiverLiveDiagnosticProtocol.ParseRequest(exact).RequestId);
        Assert.Throws<ProtocolException>(() =>
            ReceiverLiveDiagnosticProtocol.ParseRequest(exact.Append((byte)' ').ToArray()));
    }
}
