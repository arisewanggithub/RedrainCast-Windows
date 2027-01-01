using System.Threading.Channels;
using System.Diagnostics;
using RedrainCast.Receive.Core;

namespace RedrainCast.Receive.Media;

// Link the production coordinator against deterministic native-boundary doubles.
public sealed class AudioDecoder : IDisposable
{
    public static readonly List<AudioDecoder> Instances = [];
    public Action? Decoding;
    public Exception? DisposalFailure;
    public int Disposals;
    private bool decoding;
    public static void ValidateCodec(string codec) { }
    public bool SourceTimingUsable { get; set; }
    public AudioDecoder(AudioFormat format)
    {
        SourceTimingUsable = format.EstimatedAudioLed &&
            (format.Codec == "raw" || format.EstimatedSourcePcmOriginUs is not null);
        Instances.Add(this);
    }
    public void SetRecoveryBootstrap(bool initial) { }
    public DecodedAudio Decode(Packet packet)
    {
        ObjectDisposedException.ThrowIf(Disposals != 0, this);
        decoding = true;
        try { Decoding?.Invoke(); return new(packet.Payload, packet.PtsUs); }
        finally { decoding = false; }
    }
    public void Dispose()
    {
        if (decoding) throw new InvalidOperationException("Decoder disposed during decode.");
        Disposals++;
        if (DisposalFailure is { } error) throw error;
    }
}

public sealed record DecodedAudio(byte[] Data, long PtsUs);

public sealed class AudioRegulator : IDisposable
{
    public static readonly List<AudioRegulator> Instances = [];
    public static Action? Creating;
    public static Func<long>? BufferClock;
    public AudioBuffer Buffer { get; } = new(BufferClock);
    public Action? ReadingDiagnostics;
    public int DiagnosticsAfterDispose;
    public string Diagnostics
    {
        get
        {
            ReadingDiagnostics?.Invoke();
            if (Volatile.Read(ref Disposals) != 0)
            {
                Interlocked.Increment(ref DiagnosticsAfterDispose);
                throw new ObjectDisposedException(nameof(AudioRegulator));
            }
            return "regulator";
        }
    }
    public Action? Converting;
    public int Disposals, Drains;
    private bool converting;
    public AudioRegulator(bool mapWaveformSupport = false) { Instances.Add(this); Creating?.Invoke(); }
    public void Push(DecodedAudio decoded)
    {
        ObjectDisposedException.ThrowIf(Disposals != 0, this);
        converting = true;
        try
        {
            Converting?.Invoke();
            Buffer.Push(decoded.Data, decoded.PtsUs, decoded.Data.Length / 4);
        }
        finally { converting = false; }
    }
    public void BeginDrain()
    {
        if (converting) throw new InvalidOperationException("Regulator drained during conversion.");
        Drains++; Buffer.BeginDrain();
    }
    public void Dispose()
    {
        if (converting) throw new InvalidOperationException("Regulator disposed during conversion.");
        Disposals++;
    }
}

public sealed class WasapiOutput : IDisposable
{
    public static readonly List<WasapiOutput> Instances = [];
    private readonly AutoResetEvent ready = new(false);
    private readonly object gate = new();
    public readonly Channel<int> Writes = Channel.CreateBounded<int>(64);
    public readonly Channel<bool> Waits = Channel.CreateUnbounded<bool>();
    public readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource WaitCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Action? BeforePadding;
    public Action? ReadingPosition;
    public Action? Writing;
    public int? WriteResult;
    public Action? CheckingHealth;
    public Exception? HealthFailure;
    public bool Started { get; private set; }
    public long Written { get; private set; }
    public uint Capacity => 480;
    private uint padding;
    private long played;
    public int Disposals, Drains, WritesAfterDispose, HealthAfterDispose;
    public Exception? DisposalFailure;
    public int? WorkerThread;
    public Exception? StopFailure;
    public Exception? StartFailure;
    public Action? ReadingDiagnostics;
    public int DiagnosticsAfterDispose;
    public string Diagnostics
    {
        get
        {
            ReadingDiagnostics?.Invoke();
            if (Volatile.Read(ref Disposals) != 0)
            {
                Interlocked.Increment(ref DiagnosticsAfterDispose);
                throw new ObjectDisposedException(nameof(WasapiOutput));
            }
            return "output";
        }
    }
    public (uint Padding, long Played)? CachedStatistics { get { lock (gate) return (padding, played); } }
    internal AudioQ5ReserveObservation ObserveQ5Reserve()
    {
        lock (gate)
        {
            var native = Volatile.Read(ref nativeSnapshot).Clock;
            var at = native?.ObservedAtUs ?? (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
            return new(Written, padding, native, at, at, Capacity);
        }
    }
    private NativeAudioClockSnapshot nativeSnapshot = new(null);
    public Action? NativeSnapshotRead;
    private NativeAudioClockSnapshot ReadNativeSnapshot()
    {
        var snapshot = Volatile.Read(ref nativeSnapshot);
        NativeSnapshotRead?.Invoke();
        return snapshot;
    }
    internal NativeAudioClockSnapshot NativeSnapshot
    {
        get => ReadNativeSnapshot();
        set => Volatile.Write(ref nativeSnapshot, value);
    }
    public NativeAudioClock? NativeClock
    {
        get => ReadNativeSnapshot().Clock;
        set
        {
            NativeAudioClockSnapshot current;
            do { current = Volatile.Read(ref nativeSnapshot); }
            while (!ReferenceEquals(Interlocked.CompareExchange(ref nativeSnapshot,
                current with { Clock = value }, current), current));
        }
    }
    internal bool ClockTestEnabled { get; set; }
    internal NativeClockTestObservation? ClockTestObservation
    {
        get => Volatile.Read(ref nativeSnapshot).Evidence;
        set
        {
            NativeAudioClockSnapshot current;
            do { current = Volatile.Read(ref nativeSnapshot); }
            while (!ReferenceEquals(Interlocked.CompareExchange(ref nativeSnapshot,
                current with { Evidence = value }, current), current));
        }
    }
    public WasapiOutput() => Instances.Add(this);
    public static IDisposable AudioThread() => new Lease();
    private sealed class Lease : IDisposable { public void Dispose() { } }
    public long PlayedFrames() { ReadingPosition?.Invoke(); lock (gate) return played; }
    public uint BufferedFrames
    {
        get { BeforePadding?.Invoke(); lock (gate) return padding; }
    }
    public int Write(byte[] data, int offset, int frames)
    {
        lock (gate)
        {
            Writing?.Invoke();
            if (Disposals != 0) { WritesAfterDispose++; throw new ObjectDisposedException(nameof(WasapiOutput)); }
            if (WorkerThread is { } worker && worker != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("Output changed threads.");
            WorkerThread = Environment.CurrentManagedThreadId;
            if (WriteResult is { } result)
            {
                Written += result;
                padding += (uint)result;
                Writes.Writer.TryWrite(result);
                return result;
            }
            Written += frames;
            padding += (uint)frames;
            Writes.Writer.TryWrite(frames);
            return frames;
        }
    }
    public void Start()
    {
        if (StartFailure is { } error) throw error;
        Started = true;
    }
    public int WaitForBuffer(CancellationToken token)
    {
        Waiting.TrySetResult();
        Waits.Writer.TryWrite(true);
        var result = WaitHandle.WaitAny([ready, token.WaitHandle]);
        if (result == 1)
        {
            WaitCanceled.TrySetResult();
            token.ThrowIfCancellationRequested();
        }
        return result;
    }
    public void Consume(int? frames = null)
    {
        lock (gate)
        {
            var count = Math.Min(padding, (uint)(frames ?? (int)padding));
            played += count;
            padding -= count;
        }
        ready.Set();
    }
    public void Wake() => ready.Set();
    public void CheckHealth()
    {
        CheckingHealth?.Invoke();
        if (Volatile.Read(ref Disposals) != 0)
        {
            Interlocked.Increment(ref HealthAfterDispose);
            throw new ObjectDisposedException(nameof(WasapiOutput));
        }
        if (HealthFailure is { } error) throw error;
    }
    public void BeginDrain() { Drains++; }
    public void StopForRecovery() { Stopped.TrySetResult(); if (StopFailure is { } error) throw error; }
    public void Dispose() { Disposals++; ready.Dispose(); if (DisposalFailure is { } error) throw error; }
}
