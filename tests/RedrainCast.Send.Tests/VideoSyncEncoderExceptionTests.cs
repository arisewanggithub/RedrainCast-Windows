using RedrainCast.Send.Core;
using System.Runtime.InteropServices;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class VideoSyncEncoderExceptionTests
{
    [Fact]
    public void WorkerAndSessionWrappersRetainSelectedEncoderErrorClassification()
    {
        var error = new IOException("Session wrapper", new AggregateException(
            new IOException("Other cleanup"), new IOException("Worker wrapper", new VideoSyncEncoderException("Missing native timestamp."))));
        Assert.True(VideoSyncEncoderException.Contains(error));
    }

    [Fact]
    public void OrdinaryNetworkOrUnrelatedIoDoesNotBecomeAnEncoderError()
    {
        Assert.False(VideoSyncEncoderException.Contains(new IOException("Connection failed.")));
        Assert.False(VideoSyncEncoderException.Contains(new IOException("A timestamp word is not a typed error.")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectedColorCapabilityFailuresReportTheTypedWorkerReasonBeforeRetirement(bool nativeHdr)
    {
        Exception capability = nativeHdr
            ? new NotSupportedException("Initial Main10/P010 render-target support rejected.")
            : new ArgumentException("HDR-to-SDR transition rejected the FP16 source format.");
        var classified = Assert.IsType<VideoSyncEncoderException>(
            VideoSyncEncoderException.ColorConversionFailure(capability, selected: true));
        Assert.Same(capability, classified.InnerException);
        Assert.Null(VideoSyncEncoderException.ColorConversionFailure(capability, selected: false));
        var order = new List<string>();
        var failure = await Assert.ThrowsAsync<VideoSyncEncoderException>(() =>
            CaptureWorkerFailure.RunWithRetirementAsync(() => Task.FromException(classified),
                () => { order.Add("retired"); return ValueTask.CompletedTask; }, order.Add));
        Assert.Same(classified, failure);
        Assert.Equal(new[] { CaptureWorkerHandshake.VideoSyncFailureReason, "retired" }, order);
        var parent = new CaptureWorkerFailure();
        Assert.True(parent.RecordReason(order[0]));
        Assert.True(VideoSyncEncoderException.Contains(parent.Resolve(new EndOfStreamException("Worker ended."))));
    }

    [Fact]
    public void ColorCapabilityClassificationDoesNotBroadenToOrdinaryCaptureFailures()
    {
        Exception[] ordinary =
        [
            new IOException("CONGESTION: video consumer is not keeping up."),
            new TimeoutException("Capture watchdog stopped producing video."),
            new IOException("The capture source closed."),
            new OperationCanceledException("Normal stop."),
            new ObjectDisposedException("capture")
        ];
        foreach (var error in ordinary)
        {
            Assert.Null(VideoSyncEncoderException.ColorConversionFailure(error, selected: true));
            Assert.Null(CaptureWorkerHandshake.FailureReason(error));
        }
        var native = new COMException("Native color view rejected.", unchecked((int)0x80004002));
        Assert.IsType<VideoSyncEncoderException>(VideoSyncEncoderException.ColorConversionFailure(native, selected: true));
        Assert.Null(VideoSyncEncoderException.ColorConversionFailure(native, selected: false));
        var gpu = new IOException("Conversion failed during native GPU view creation.");
        Assert.IsType<VideoSyncEncoderException>(
            VideoSyncEncoderException.ColorConversionFailure(gpu, selected: true, nativeFailure: true));
        Assert.Null(VideoSyncEncoderException.ColorConversionFailure(gpu, selected: false, nativeFailure: true));
    }

    [Fact]
    public void WgcConverterCreationAndBothFramePathsUseTheNarrowSharedClassifier()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "WindowsVideoSource.cs.txt"));
        Assert.Equal(1, source.Split("new GpuProcessor(", StringSplitOptions.None).Length - 1);
        Assert.Equal(1, source.Split("processor.ConvertInto(", StringSplitOptions.None).Length - 1);
        Assert.Equal(2, source.Split("processor = CreateColorProcessor(", StringSplitOptions.None).Length - 1);
        Assert.Equal(2, source.Split("ConvertColorFrame(processor,", StringSplitOptions.None).Length - 1);
        Assert.Contains("VideoSyncEncoderException.ColorConversionFailure(error, SelectedTiming,", source);
        Assert.Contains("nativeFailure: error is SharpGenException or IOException { InnerException: SharpGenException }", source);
    }

    [Theory]
    [InlineData(true, true, 0x80070057u, true)]
    [InlineData(true, true, 0x887A0004u, true)]
    [InlineData(false, true, 0x80070057u, false)]
    [InlineData(false, true, 0x887A0004u, false)]
    [InlineData(true, false, 0x80070057u, false)]
    [InlineData(true, false, 0x887A0004u, false)]
    [InlineData(true, true, 0x8007000Eu, false)]
    [InlineData(true, true, 0x887A0005u, false)]
    [InlineData(true, true, 0x887A0006u, false)]
    [InlineData(true, true, 0x887A0007u, false)]
    [InlineData(true, true, 0x887A0020u, false)]
    [InlineData(true, true, 0x887A0001u, false)]
    [InlineData(true, true, 0x80004005u, false)]
    public void OnlySelectedP010DescriptorOrUnsupportedResultsBecomeTypedAllocationFailures(
        bool selected, bool p010, uint result, bool typed)
    {
        var cause = new COMException("Injected native surface allocation result.", unchecked((int)result));
        var failure = VideoSyncEncoderException.NativeHdrSurfaceAllocationFailure(cause, selected, p010, cause.HResult);
        if (typed)
        {
            var classified = Assert.IsType<VideoSyncEncoderException>(failure);
            Assert.Same(cause, classified.InnerException);
            Assert.Equal(CaptureWorkerHandshake.VideoSyncFailureReason, CaptureWorkerHandshake.FailureReason(classified));
        }
        else Assert.Null(failure);
    }
}
