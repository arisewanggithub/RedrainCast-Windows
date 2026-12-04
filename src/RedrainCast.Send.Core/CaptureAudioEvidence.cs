using System.Collections.Immutable;
using System.Numerics;

namespace RedrainCast.Send.Core;

// These spans record observed input only. They do not prove that capture lost no samples.
internal readonly record struct CaptureAudioSpan(long Start, long End, long AnchorFrame, BigInteger AnchorNs)
{
    public long TimestampUs(long frame)
    {
        if (Start < 0 || End <= Start || frame < Start || frame >= End ||
            AnchorFrame < 0 || AnchorNs < 0)
            throw new IOException("Invalid or uncovered diagnostic capture boundary.");
        var numerator = AnchorNs * 48_000 + ((BigInteger)frame - AnchorFrame) * 1_000_000_000;
        if (numerator < 0) throw new IOException("Diagnostic capture boundary precedes zero.");
        var timestamp = numerator / 48_000_000;
        if (timestamp > long.MaxValue) throw new IOException("Diagnostic capture boundary exceeds the wire timestamp range.");
        return (long)timestamp;
    }

    public CaptureAudioSpan Slice(long start, long end)
    {
        if (start < Start || end > End || start >= end)
            throw new IOException("Invalid diagnostic capture span slice.");
        // Keep the original anchor even if it is outside this slice.
        return this with { Start = start, End = end };
    }
}

internal sealed class CaptureAudioEpoch
{
    private long nextFrame;
    private ulong? previousQpc;
    private string? retired;

    public void Retire(string reason) => Interlocked.CompareExchange(ref retired, reason, null);

    public void Check()
    {
        if (Volatile.Read(ref retired) is { } reason)
            throw new IOException($"Diagnostic capture epoch retired: {reason}");
    }

    public CaptureAudioEvidence Observe(ulong qpc100ns, int frames, uint flags, bool first)
    {
        Check();
        if (frames <= 0 || (flags & ~7u) != 0 || (flags & 4) != 0 ||
            (!first && (flags & 1) != 0) || first != (nextFrame == 0) ||
            previousQpc is { } previous && qpc100ns < previous)
        {
            Retire("invalid capture observation");
            Check();
        }
        try
        {
            var start = nextFrame;
            nextFrame = checked(start + frames);
            previousQpc = qpc100ns;
            return new(this, [new(start, nextFrame, start, (BigInteger)qpc100ns * 100)]);
        }
        catch (OverflowException)
        {
            Retire("capture frame index overflow");
            throw;
        }
    }
}

internal enum CaptureAudioEvidenceStatus { Unverified }

internal sealed record CaptureAudioEvidence(CaptureAudioEpoch Epoch, ImmutableArray<CaptureAudioSpan> Spans)
{
    public CaptureAudioEvidenceStatus Status => CaptureAudioEvidenceStatus.Unverified;

    public long TimestampUs(long frame)
    {
        Epoch.Check();
        foreach (var span in Spans)
            if (frame >= span.Start && frame < span.End)
                return span.TimestampUs(frame);
        throw new IOException("Diagnostic capture boundary is not covered.");
    }
}

internal sealed class CaptureAudioFraming
{
    private const int MaximumSpansPerFrame = 128;
    private readonly List<CaptureAudioSpan> pending = [];
    private CaptureAudioEpoch? epoch;
    private long nextFrame;

    public void Validate(AudioPacket packet)
    {
        var evidence = packet.CaptureEvidence ?? throw new IOException("Diagnostic capture evidence is missing.");
        evidence.Epoch.Check();
        if (evidence.Spans.IsDefaultOrEmpty)
            throw new IOException("Diagnostic capture spans are missing.");
        if (epoch is not null && !ReferenceEquals(epoch, evidence.Epoch))
        {
            epoch.Retire("capture epoch changed");
            evidence.Epoch.Retire("capture epoch changed");
            throw new IOException("Diagnostic capture epoch changed.");
        }
        epoch = evidence.Epoch;
        long count = 0;
        foreach (var span in evidence.Spans)
        {
            if (span.Start != nextFrame || span.End <= span.Start || span.AnchorFrame < 0 || span.AnchorNs < 0)
                throw new IOException("Diagnostic capture spans are discontinuous.");
            count = checked(count + span.End - span.Start);
            nextFrame = span.End;
        }
        if (count != packet.Data.Length / 4)
            throw new IOException("Diagnostic capture spans do not match PCM.");
    }

    public void Add(CaptureAudioEvidence evidence, int offsetFrames, int frames)
    {
        evidence.Epoch.Check();
        var start = checked(evidence.Spans[0].Start + offsetFrames);
        var end = checked(start + frames);
        foreach (var span in evidence.Spans)
        {
            var from = Math.Max(start, span.Start);
            var to = Math.Min(end, span.End);
            if (from >= to) continue;
            if (pending.Count == MaximumSpansPerFrame)
                throw new IOException("Diagnostic capture span capacity exceeded.");
            pending.Add(span.Slice(from, to));
        }
    }

    public CaptureAudioEvidence Take()
    {
        var owner = epoch ?? throw new IOException("Diagnostic capture epoch is missing.");
        owner.Check();
        var result = new CaptureAudioEvidence(owner, pending.ToImmutableArray());
        pending.Clear();
        return result;
    }

    public void Retire(string reason) => epoch?.Retire(reason);
}
