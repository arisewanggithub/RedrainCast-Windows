#if DEBUG
using RedrainCast.Receive.Core;

namespace RedrainCast.App;

public sealed partial class MainWindow
{
    private async Task HandleVideoCutKeyAsync(Windows.System.VirtualKey key)
    {
        try
        {
            var server = receiver ?? throw new InvalidOperationException("Receiver is not running.");
            var snapshot = server.VideoCutSnapshot ??
                throw new InvalidOperationException("No diagnostic-capable recovery video session.");
            // Native fencing can wait for an in-flight decode/present. Keep the UI responsive;
            // the captured revision makes competing controls fail rather than replace ownership.
            if (key != Windows.System.VirtualKey.Number9)
                snapshot = await Task.Run(() => server.SetVideoCut(snapshot,
                    (DebugVideoCutMode)((int)key - (int)Windows.System.VirtualKey.Number0)));
            Diagnostic($"LOCAL VIDEO CUT: {System.Text.Json.JsonSerializer.Serialize(snapshot)}");
        }
        catch (Exception error) { Report(error); }
    }
}
#endif
