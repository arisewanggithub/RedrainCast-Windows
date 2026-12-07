using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class SetupControlReaderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedPingsCannotRenewOverallDeadline(bool preparing)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var deadline = new CancellationTokenSource();
        using var input = new MemoryStream();
        for (var nonce = 0; nonce < 10; nonce++)
            await Wire.WriteAsync(input, Message.Control(MessageType.Ping, 0, new { nonce }), limit.Token);
        input.Position = 0;
        var started = 0;
        var completed = 0;
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reader = new SetupControlReader(input, async (_, token) =>
        {
            if (++started == 1) deadline.CancelAfter(TimeSpan.FromMilliseconds(250));
            await Task.Delay(TimeSpan.FromMilliseconds(100), token);
            completed++;
        }, limit.Token);
        async Task Prepare(CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { retired.TrySetResult(); }
        }

        Task operation = preparing
            ? reader.PrepareAsync(Prepare, deadline.Token)
            : reader.ReadReplyAsync(deadline.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(limit.Token));

        Assert.True(deadline.IsCancellationRequested);
        Assert.InRange(started, 1, 9);
        Assert.True(completed < 10);
        if (preparing) Assert.True(retired.Task.IsCompleted);
    }

    [Fact]
    public async Task CancellingStalledPongWriteJoinsPreparation()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = new CancellationTokenSource();
        using var input = new MemoryStream();
        await Wire.WriteAsync(input, Message.Control(MessageType.Ping, 0, new { nonce = -7 }), limit.Token);
        input.Position = 0;
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reader = new SetupControlReader(input, async (_, token) =>
        {
            writing.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }, limit.Token);
        var operation = reader.PrepareAsync(async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { retired.TrySetResult(); }
        }, stop.Token);
        await writing.Task.WaitAsync(limit.Token);

        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(limit.Token));
        Assert.True(retired.Task.IsCompleted);
    }

    [Fact]
    public async Task CancelledPreparationRetiresItsOneOutstandingRead()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = new CancellationTokenSource();
        using var input = new BlockedReadStream();
        await using var reader = new SetupControlReader(input,
            (_, _) => throw new InvalidOperationException("No frame was received."), limit.Token);
        var operation = reader.PrepareAsync(token => Task.Delay(Timeout.Infinite, token), stop.Token);
        await input.Started.Task.WaitAsync(limit.Token);
        Assert.Equal(1, input.ActiveReads);

        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(limit.Token));
        await reader.DisposeAsync();
        Assert.Equal(0, input.ActiveReads);
        Assert.Equal(1, input.MaximumActiveReads);
        Assert.True(input.Retired.Task.IsCompleted);
    }

    [Fact]
    public async Task PreparationHandoffWaitsForStartedPongWrite()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var input = new MemoryStream();
        await Wire.WriteAsync(input, Message.Control(MessageType.Ping, 0, new { nonce = 7 }), limit.Token);
        await Wire.WriteAsync(input, Message.Control(MessageType.SessionAccept, 19, new { }), limit.Token);
        input.Position = 0;
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeRetired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparationRetired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reader = new SetupControlReader(input, async (_, token) =>
        {
            writing.TrySetResult();
            await writeRetired.Task.WaitAsync(token);
        }, limit.Token);
        var operation = reader.PrepareAsync(async token =>
        {
            await prepared.Task.WaitAsync(token);
            preparationRetired.TrySetResult();
        }, limit.Token);
        await writing.Task.WaitAsync(limit.Token);
        try
        {
            prepared.TrySetResult();
            await preparationRetired.Task.WaitAsync(limit.Token);
            Assert.False(operation.IsCompleted);
        }
        finally { writeRetired.TrySetResult(); }
        await operation.WaitAsync(limit.Token);

        var acceptance = await reader.ReadReplyAsync(limit.Token);
        Assert.Equal(MessageType.SessionAccept, acceptance.Type);
        Assert.Equal(19, acceptance.Session);
    }

    private sealed class BlockedReadStream : Stream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Retired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ActiveReads { get; private set; }
        public int MaximumActiveReads { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ActiveReads++;
            MaximumActiveReads = Math.Max(MaximumActiveReads, ActiveReads);
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
            finally
            {
                ActiveReads--;
                Retired.TrySetResult();
            }
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
