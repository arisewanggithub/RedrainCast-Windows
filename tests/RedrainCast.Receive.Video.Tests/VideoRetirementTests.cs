using System.Reflection;
using System.Runtime.CompilerServices;
using RedrainCast.Receive.Media;
using Xunit;

namespace RedrainCast.Receive.Video.Tests;

public sealed class VideoRetirementTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static FieldInfo Field(string name) => typeof(VideoPlayback).GetField(name, Private)!;

    [Theory]
    [InlineData("resizeFailure")]
    [InlineData("renderFailure")]
    public async Task OperationalFailureDoesNotPreventNativeRetirement(string healthField)
    {
        // Avoid allocating a GPU: exercise retirement with an already-disposed native decoder.
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        var decoder = (HardwareDecoder)RuntimeHelpers.GetUninitializedObject(typeof(HardwareDecoder));
        typeof(HardwareDecoder).GetField("disposed", Private)!.SetValue(decoder, true);
        Field("decoder").SetValue(playback, decoder);
        Field("decoderGate").SetValue(playback, new object());
        Field("renderGate").SetValue(playback, new object());
        var mailboxType = Field("mailbox").FieldType;
        var mailbox = typeof(VideoRetirementTests).GetMethod(nameof(Mailbox), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(mailboxType.GenericTypeArguments).Invoke(null, [mailboxType])!;
        Field("mailbox").SetValue(playback, mailbox);
        var failure = new IOException("operational GPU failure");
        Field(healthField).SetValue(playback, failure);
        if (healthField == "renderFailure") Field("renderTask").SetValue(playback, Task.FromException(failure));
        AssertHealthFailure(playback, healthField, failure);

        await playback.RetireRecoveryTrackAsync(1);
        Assert.True((bool)Field("decoderRetired").GetValue(playback)!);
        Assert.True((bool)Field("videoSuspended").GetValue(playback)!);
        Assert.Equal(1L, mailboxType.GetProperty("Revision")!.GetValue(mailbox));
        await playback.RetireRecoveryTrackAsync(1);
        AssertHealthFailure(playback, healthField, failure);
    }

    [Fact]
    public async Task OperationalFailureDoesNotMaskActualCleanupFailure()
    {
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("decoderGate").SetValue(playback, new object());
        Field("renderGate").SetValue(playback, new object());
        Field("renderFailure").SetValue(playback, new IOException("old renderer failure"));
        var mailboxType = Field("mailbox").FieldType;
        var failure = new IOException("frame release failed");
        var mailbox = typeof(VideoRetirementTests).GetMethod(nameof(FailingMailbox), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(mailboxType.GenericTypeArguments).Invoke(null, [mailboxType, failure])!;
        mailboxType.GetField("pending", Private)!.SetValue(mailbox,
            RuntimeHelpers.GetUninitializedObject(mailboxType.GenericTypeArguments[0]));
        Field("mailbox").SetValue(playback, mailbox);

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => playback.RetireRecoveryTrackAsync(1).AsTask()));
        Assert.False((bool)Field("decoderRetired").GetValue(playback)!);
    }

    private static object Mailbox<T>(Type type) where T : class =>
        Activator.CreateInstance(type, (Action)(() => { }), (Action<T, string>)((_, _) => { }), null)!;

    private static void AssertHealthFailure(VideoPlayback playback, string field, Exception failure)
    {
        if (field == "resizeFailure")
        {
            var error = Assert.Throws<RedrainCast.Receive.Core.ProtocolException>(() => playback.CheckTrackHealth(1));
            Assert.Equal("INTERNAL", error.Code);
            Assert.Same(failure, error.Data["DisplayFailure"]);
        }
        else Assert.Same(failure, Assert.Throws<IOException>(() => playback.CheckTrackHealth(1)).InnerException);
    }

    private static object FailingMailbox<T>(Type type, Exception failure) where T : class =>
        Activator.CreateInstance(type, (Action)(() => { }), (Action<T, string>)((_, _) => throw failure), null)!;
}
