using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

internal sealed class SetupControlReader(
    Stream stream, Func<Message, CancellationToken, Task> send, CancellationToken lifetime) : IAsyncDisposable
{
    private readonly CancellationTokenSource reading = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    private Task<Message>? pending;
    private bool disposed;

    private Task<Message> Pending => pending ??= Wire.ReadAsync(stream, reading.Token).AsTask();

    private async Task<Message> ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var read = Pending;
        try { return await read.WaitAsync(token); }
        finally
        {
            if (read.IsCompleted) pending = null;
        }
    }

    public async Task PrepareAsync(Func<CancellationToken, Task> prepare, CancellationToken token)
    {
        using var preparationStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var preparation = prepare(preparationStop.Token);
        try
        {
            while (!preparation.IsCompleted)
            {
                var read = Pending;
                await Task.WhenAny(preparation, read).WaitAsync(token);
                // Transfer a partial frame intact to acceptance instead of cancelling and restarting its read.
                if (!read.IsCompleted) break;
                var packet = await ReadAsync(token);
                if (!await HandleSetupControlAsync(packet, token))
                {
                    if (packet.Session != 0) throw new ProtocolException("Setup control requires session zero.");
                    if (packet.Type == MessageType.Reject)
                        throw new IOException($"Receiver rejected session setup: {packet.Json()}");
                    throw new ProtocolException("Expected setup liveness or STOP during capture preparation.");
                }
            }
            await preparation;
        }
        catch (Exception failure)
        {
            var failures = new List<Exception> { failure };
            preparationStop.Cancel();
            try { await preparation; }
            catch (OperationCanceledException) when (preparationStop.IsCancellationRequested) { }
            catch (Exception cleanup) when (!ReferenceEquals(cleanup, failure))
            {
                failures.Add(cleanup);
            }
            catch (Exception same) when (ReferenceEquals(same, failure)) { }
            try { await CancelReadAsync(); }
            catch (Exception cleanup) { failures.Add(cleanup); }
            if (failures.Count > 1) throw new AggregateException(failures);
            throw;
        }
    }

    public async Task<Message> ReadReplyAsync(CancellationToken token)
    {
        while (true)
        {
            var packet = await ReadAsync(token);
            if (!await HandleSetupControlAsync(packet, token)) return packet;
        }
    }

    private async Task<bool> HandleSetupControlAsync(Message packet, CancellationToken token)
    {
        if (packet.Type is not (MessageType.Ping or MessageType.Pong or MessageType.Stop)) return false;
        if (packet.Session != 0) throw new ProtocolException("Setup control requires session zero.");
        if (packet.Type == MessageType.Stop)
        {
            var reason = StrictJson.String(packet.Json(), "reason", 1024);
            await send(Message.Control(MessageType.SessionEnd, 0, JsonData.Object(("reason", reason))), token);
            throw new IOException("Receiver stopped session setup.");
        }
        var nonce = StrictJson.Integer(packet.Json(), "nonce");
        if (packet.Type == MessageType.Ping)
            await send(Message.Control(MessageType.Pong, 0, JsonData.Object(("nonce", nonce))), token);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        try { await CancelReadAsync(); }
        finally { reading.Dispose(); }
    }

    private async Task CancelReadAsync()
    {
        reading.Cancel();
        try
        {
            if (pending is { } read) await read;
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
        finally { pending = null; }
    }
}
