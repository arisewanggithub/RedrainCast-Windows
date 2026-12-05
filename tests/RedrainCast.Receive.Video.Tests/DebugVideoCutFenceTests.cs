#if DEBUG
using System.Reflection;
using System.Runtime.CompilerServices;
using RedrainCast.Receive.Media;
using Xunit;

namespace RedrainCast.Receive.Video.Tests;

public sealed class DebugVideoCutFenceTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static FieldInfo Field(string name) => typeof(VideoPlayback).GetField(name, Private)!;

    private static VideoPlayback Playback(Action<string> released, AutoResetEvent wake)
    {
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("decoderGate").SetValue(playback, new object());
        Field("renderGate").SetValue(playback, new object());
        Field("renderWake").SetValue(playback, wake);
        var type = Field("mailbox").FieldType;
        var mailbox = typeof(DebugVideoCutFenceTests).GetMethod(nameof(Mailbox), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(type.GenericTypeArguments).Invoke(null, [type, released])!;
        type.GetField("pending", Private)!.SetValue(mailbox, RuntimeHelpers.GetUninitializedObject(type.GenericTypeArguments[0]));
        Field("mailbox").SetValue(playback, mailbox);
        return playback;
    }

    [Fact]
    public void NativeFenceReleasesPendingAndRejectsLatePublication()
    {
        using var wake = new AutoResetEvent(false);
        var releases = new List<string>();
        var playback = Playback(releases.Add, wake);
        var mailbox = Field("mailbox").GetValue(playback)!;
        var type = mailbox.GetType();
        playback.FenceVideoCut();
        Assert.Equal(["diagnostic_cut"], releases);
        Assert.True((bool)Field("diagnosticOutputSuppressed").GetValue(playback)!);
        Assert.False((bool)type.GetProperty("HasPending")!.GetValue(mailbox)!);
        var late = RuntimeHelpers.GetUninitializedObject(type.GenericTypeArguments[0]);
        Assert.False((bool)type.GetMethod("Publish")!.Invoke(mailbox, [late, 0L])!);
        Assert.Equal(["diagnostic_cut", "generation_retired"], releases);
    }

    [Fact]
    public void NativeFenceDoesNotHideOutputReleaseFailures()
    {
        using var wake = new AutoResetEvent(false);
        var failure = new IOException("diagnostic output release failed");
        var playback = Playback(_ => throw failure, wake);
        Assert.Same(failure, Assert.Throws<IOException>(() => playback.FenceVideoCut()));
        Assert.True((bool)Field("diagnosticOutputSuppressed").GetValue(playback)!);
    }

    private static object Mailbox<T>(Type type, Action<string> released) where T : class =>
        Activator.CreateInstance(type, (Action)(() => { }), (Action<T, string>)((_, reason) => released(reason)), null)!;
}
#endif
