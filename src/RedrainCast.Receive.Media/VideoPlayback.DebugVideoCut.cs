#if DEBUG
using RedrainCast.Receive.Core;

namespace RedrainCast.Receive.Media;

public sealed partial class VideoPlayback : IDebugVideoCutPlayback
{
    public RedrainCast.Protocol.OptionalFeatureCapabilities OptionalFeatures =>
        RedrainCast.Protocol.DiagnosticFeatureIds.VideoDropPoints;
    private DebugVideoCut? videoCut;
    private volatile bool diagnosticOutputSuppressed;

    public void AttachVideoCut(DebugVideoCut control) => videoCut = control;

    public void FenceVideoCut()
    {
        lock (decoderGate)
        lock (renderGate)
        {
            ObjectDisposedException.ThrowIf(disposed || sessionStopped, this);
            diagnosticOutputSuppressed = true;
            mailbox.Reset("diagnostic_cut");
            heldFrame?.Dispose(); heldFrame = null;
            lastFrame?.Dispose(); lastFrame = null;
        }
        renderWake.Set();
    }
}
#endif
