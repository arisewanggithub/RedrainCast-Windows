using System.Diagnostics;
using System.Text.Json;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

// A separate opt-in producer scope: Consumed means local intake returned true, never peer consumption.
internal sealed class SenderPostAdmissionObservation(DirectTelemetryObserver observer)
{
    private readonly object gate = new();
    private Task readerSettlement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
    private bool started, readerFailed, joinFailed, projectionFailed, sealedProducer;
    internal long ConnectionOrdinal { get; private set; }

    internal Task ReaderSettlement
    {
        get { lock (gate) return readerSettlement; }
    }
    internal bool ReaderCompleted => ReaderSettlement.IsCompleted;
    internal bool Failed
    {
        get { lock (gate) return readerFailed || joinFailed || projectionFailed; }
    }
    internal bool ProducerCompleted
    {
        get
        {
            lock (gate)
                return sealedProducer && started && ReaderCompleted && !readerFailed && !joinFailed && !projectionFailed;
        }
    }

    internal void RecordFailure()
    {
        lock (gate) readerFailed = true;
    }

    internal Task RunReaderAsync(Func<Task> read, long connectionOrdinal)
    {
        lock (gate)
        {
            if (started || sealedProducer || connectionOrdinal <= 0)
            {
                projectionFailed = true;
                observer.TryWrite(default);
                throw new InvalidOperationException("The intake observation reader is no longer available.");
            }
            ConnectionOrdinal = connectionOrdinal;
            started = true;
            return readerSettlement = ReadObservedAsync(read);
        }
    }

    private async Task ReadObservedAsync(Func<Task> read)
    {
        try { await read(); }
        catch
        {
            lock (gate) readerFailed = true;
            throw;
        }
    }

    // The budget bounds observation teardown, not the actual reader's settlement.
    internal async Task SealAfterReaderAsync()
    {
        Task? reader;
        lock (gate) reader = started ? readerSettlement : null;
        try
        {
            if (reader is not null)
                await reader.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException)
        {
            lock (gate) joinFailed = true;
            Trace.TraceError("Sender intake observation reader did not complete within its fence budget.");
        }
        catch (Exception)
        {
            RecordFailure();
            Trace.TraceError("Sender intake observation reader settled unsuccessfully.");
        }
        finally { lock (gate) sealedProducer = true; }
    }

    // Called only after the actual reader's AcceptReceiver returned true.
    internal void ObserveAccepted(Message packet, long connectionOrdinal)
    {
        lock (gate)
        {
            if (!started || sealedProducer || connectionOrdinal != ConnectionOrdinal)
            {
                projectionFailed = true;
                observer.TryWrite(default);
                return;
            }
            try
            {
                DirectTelemetryStatusSnapshot? status = null;
                DirectTelemetryTerminalSnapshot? terminal = null;
                DirectTelemetryControlType type;
                if (packet.Type == MessageType.Status)
                {
                    var batch = SessionTelemetryV2.Parse(packet.Payload, TelemetryEndpoint.Receiver, true);
                    status = new(SessionTelemetryV2.Version, batch.Sequence, batch.AtNs, batch.Final,
                        batch.Dropped, batch.Coalesced, batch.Omitted, batch.Unsent,
                        batch.Current.Count, batch.Events.Count,
                        batch.FirstPressure is not null, batch.FirstFailure is not null);
                    type = DirectTelemetryControlType.Status;
                }
                else
                {
                    type = packet.Type switch
                    {
                        MessageType.Stop => DirectTelemetryControlType.Stop,
                        MessageType.SessionEnd => DirectTelemetryControlType.SessionEnd,
                        MessageType.Error => DirectTelemetryControlType.Error,
                        _ => throw new FormatException("Invalid admitted telemetry control type.")
                    };
                    var json = packet.Json();
                    if (packet.Type == MessageType.Error && !StrictJson.Boolean(json, "fatal"))
                        throw new FormatException("Nonfatal telemetry terminal.");
                    var parsed = TelemetryTerminal.Parse(json, true);
                    var sequence = Absent<long>();
                    if (json.TryGetProperty("finalSeq", out var value))
                        sequence = value.ValueKind == JsonValueKind.Null
                            ? new(DirectTelemetryFieldState.Null, DirectTelemetryJsonKind.Null, null)
                            : new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, parsed.FinalSequence);
                    DirectTelemetryField<bool> cleanup = json.TryGetProperty("cleanupSucceeded", out _)
                        ? new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Boolean, parsed.CleanupSucceeded)
                        : Absent<bool>();
                    DirectTelemetryField<TelemetryFinalSkipReason> skip = json.TryGetProperty("finalSkipReason", out _)
                        ? new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, parsed.FinalSkipReason)
                        : Absent<TelemetryFinalSkipReason>();
                    terminal = new(sequence, cleanup, skip);
                }
                var atNs = (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency);
                if (!observer.TryWrite(new(TelemetryEndpoint.Sender, connectionOrdinal, atNs,
                    status.HasValue ? DirectTelemetryStage.Status : DirectTelemetryStage.Terminal,
                    DirectTelemetryDirection.Inbound, DirectTelemetryPhase.Consumed,
                    DirectTelemetryProvenance.ReceivedValidated, type,
                    DirectTelemetryValidation.Valid, DirectTelemetryIssue.None,
                    Status: status, Terminal: terminal)))
                    projectionFailed = true;
            }
            catch (Exception error) when (error is FormatException or ProtocolException or
                System.Text.Json.JsonException or InvalidOperationException or OverflowException or ArgumentException)
            {
                projectionFailed = true;
                observer.TryWrite(default);
                Trace.TraceError("Admitted receiver telemetry could not be projected.");
            }
        }
    }

    private static DirectTelemetryField<T> Absent<T>() where T : struct =>
        new(DirectTelemetryFieldState.Absent, DirectTelemetryJsonKind.Missing, null);
}
