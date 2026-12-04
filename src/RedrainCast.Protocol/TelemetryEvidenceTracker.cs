using System.Text.Json;

namespace RedrainCast.Protocol;

public enum TelemetryFinalSkipReason { PreparationTimeout, PreparationFailed, Unavailable, WriteSkipped }

public sealed record TelemetryTerminal(long? FinalSequence, bool? CleanupSucceeded,
    TelemetryFinalSkipReason? FinalSkipReason)
{
    /// <summary>Reads telemetry extensions from an already validated STOP, SESSION_END or ERROR object.</summary>
    public static TelemetryTerminal Parse(JsonElement terminal, bool negotiated)
    {
        SessionTelemetryV2.Require(negotiated, "Unnegotiated telemetry terminal.");
        ProtocolJson.Validate(terminal, 16);
        SessionTelemetryV2.Require(terminal.ValueKind == JsonValueKind.Object, "Invalid telemetry terminal.");
        long? sequence = null;
        bool? cleanup = null;
        TelemetryFinalSkipReason? skip = null;
        if (terminal.TryGetProperty("finalSeq", out var final) && final.ValueKind != JsonValueKind.Null)
        {
            sequence = SessionTelemetryV2.Nonnegative(final);
            SessionTelemetryV2.Require(sequence > 0, "Invalid terminal final sequence.");
        }
        if (terminal.TryGetProperty("cleanupSucceeded", out var success))
        {
            SessionTelemetryV2.Require(success.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "Invalid terminal cleanup outcome.");
            cleanup = success.GetBoolean();
        }
        if (terminal.TryGetProperty("finalSkipReason", out var reason))
        {
            SessionTelemetryV2.Require(reason.ValueKind == JsonValueKind.String, "Invalid final skip reason.");
            skip = reason.GetString() switch
            {
                "PREPARATION_TIMEOUT" => TelemetryFinalSkipReason.PreparationTimeout,
                "PREPARATION_FAILED" => TelemetryFinalSkipReason.PreparationFailed,
                "UNAVAILABLE" => TelemetryFinalSkipReason.Unavailable,
                "WRITE_SKIPPED" => TelemetryFinalSkipReason.WriteSkipped,
                _ => throw new FormatException("Unknown final skip reason.")
            };
        }
        SessionTelemetryV2.Require(sequence is null || skip is null, "Final sequence conflicts with skip reason.");
        return new(sequence, cleanup, skip);
    }
}

[Flags]
public enum TelemetryIncompleteReason
{
    None = 0, Unsupported = 1, MissingFinal = 2, MissingTerminal = 4,
    MissingFinalReference = 8, FinalSequenceMismatch = 16, CleanupUnknown = 32,
    CleanupFailed = 64, FinalSkipped = 128, PublicationGap = 256, ControlLost = 512
}

/// <summary>Single-owner, constant-space accounting. Publication gaps never mean lost media.</summary>
public sealed class TelemetryEvidenceTracker(TelemetryEndpoint endpoint, bool negotiated)
{
    public long LastSequence { get; private set; }
    public long MissingPublications { get; private set; }
    public long? FinalSequence { get; private set; }
    public TelemetryTerminal? Terminal { get; private set; }
    public bool ControlLost { get; private set; }

    public TelemetryBatch Accept(ReadOnlySpan<byte> payload)
    {
        var batch = SessionTelemetryV2.Parse(payload, endpoint, negotiated);
        SessionTelemetryV2.Require(Terminal is null && FinalSequence is null && !ControlLost,
            "Telemetry received after final/terminal/control loss.");
        SessionTelemetryV2.Require(batch.Sequence > LastSequence, "Non-increasing telemetry sequence.");
        // Missing counts cannot overflow: disjoint gaps are bounded by the latest int64 sequence.
        MissingPublications += batch.Sequence - LastSequence - 1;
        LastSequence = batch.Sequence;
        if (batch.Final) FinalSequence = batch.Sequence;
        return batch;
    }

    public void AcceptTerminal(JsonElement terminal)
    {
        var parsed = TelemetryTerminal.Parse(terminal, negotiated);
        SessionTelemetryV2.Require(Terminal is null && !ControlLost, "Repeated terminal or terminal after control loss.");
        Terminal = parsed;
    }

    public void MarkControlLost() => ControlLost = true;

    public TelemetryIncompleteReason IncompleteReasons
    {
        get
        {
            if (!negotiated) return TelemetryIncompleteReason.Unsupported;
            var reasons = TelemetryIncompleteReason.None;
            if (FinalSequence is null) reasons |= TelemetryIncompleteReason.MissingFinal;
            if (MissingPublications > 0) reasons |= TelemetryIncompleteReason.PublicationGap;
            if (ControlLost) reasons |= TelemetryIncompleteReason.ControlLost;
            if (Terminal is not { } terminal) return reasons | TelemetryIncompleteReason.MissingTerminal;
            if (terminal.FinalSequence is null) reasons |= TelemetryIncompleteReason.MissingFinalReference;
            else if (FinalSequence is not null && FinalSequence != terminal.FinalSequence)
                reasons |= TelemetryIncompleteReason.FinalSequenceMismatch;
            if (terminal.CleanupSucceeded is null) reasons |= TelemetryIncompleteReason.CleanupUnknown;
            else if (!terminal.CleanupSucceeded.Value) reasons |= TelemetryIncompleteReason.CleanupFailed;
            if (terminal.FinalSkipReason is not null) reasons |= TelemetryIncompleteReason.FinalSkipped;
            return reasons;
        }
    }

    /// <summary>Receiver terminal completeness permits publication gaps; loss accounting remains visible.</summary>
    public bool Complete => (IncompleteReasons & ~(endpoint == TelemetryEndpoint.Receiver
        ? TelemetryIncompleteReason.PublicationGap : TelemetryIncompleteReason.None)) == TelemetryIncompleteReason.None;
}
