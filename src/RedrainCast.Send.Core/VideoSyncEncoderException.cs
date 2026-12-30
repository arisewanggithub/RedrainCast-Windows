using System.Runtime.InteropServices;

namespace RedrainCast.Send.Core;

public sealed class VideoSyncEncoderException(string detail, Exception? inner = null)
    : IOException($"Selected video sync encoder/timestamp incompatibility: {detail}", inner)
{
    public static VideoSyncEncoderException? ColorConversionFailure(Exception error, bool selected,
        bool nativeFailure = false) =>
        selected && !Contains(error) &&
        (nativeFailure || error is NotSupportedException or ArgumentException or COMException)
            ? new($"GPU color conversion cannot honor the selected source/output format. {error.Message}", error)
            : null;

    public static VideoSyncEncoderException? NativeHdrSurfaceAllocationFailure(Exception error, bool selected,
        bool p010, int result) =>
        selected && p010 && unchecked((uint)result) is 0x80070057 or 0x887A0004
            ? new($"Native HDR P010 render-target descriptor rejected (HRESULT=0x{unchecked((uint)result):X8}). {error.Message}", error)
            : null;

    public static bool Contains(Exception error) =>
        error is VideoSyncEncoderException ||
        error is AggregateException aggregate && aggregate.InnerExceptions.Any(Contains) ||
        error.InnerException is { } inner && Contains(inner);
}
