using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RedrainCast.Protocol;

namespace RedrainCast.Receive.Core;

internal sealed class ReceiverDirectTelemetryProjection(DirectTelemetryObserver observer)
{
    private int failed;

    public bool Failed => Volatile.Read(ref failed) != 0;

    private sealed class Ordinals
    {
        public long Next;
    }

    private static readonly ConditionalWeakTable<DirectTelemetryObserver, Ordinals> Connections = new();

    public long AllocateConnection() => Project(() =>
    {
        var ordinals = Connections.GetValue(observer, _ => new());
        lock (ordinals) return ordinals.Next = checked(ordinals.Next + 1);
    }) ?? 0;

    public T? Project<T>(Func<T> project) where T : struct
    {
        try { return project(); }
        catch (Exception)
        {
            ProjectionFailed();
            return null;
        }
    }

    public void Record(Func<DirectTelemetryObservation> project)
    {
        try
        {
            var value = project();
            if (!observer.TryWrite(in value)) Interlocked.Exchange(ref failed, 1);
        }
        catch (Exception) { ProjectionFailed(); }
    }

    private void ProjectionFailed()
    {
        Interlocked.Exchange(ref failed, 1);
        try { _ = observer.TryWrite(default); }
        catch (Exception)
        {
            // The persistent latch is the evidence failure signal if counting also fails.
            Interlocked.Exchange(ref failed, 1);
        }
    }

    public async Task WriteTelemetryAsync(Packet packet, Func<Task> write,
        ReceiverDirectTelemetryOperations operations, long connectionOrdinal)
    {
        using var operation = operations.Begin();
        DirectTelemetryStatusSnapshot? status = null;
        DirectTelemetryTerminalSnapshot? terminal = null;
        if (operation is not null)
        {
            if (packet.Type == PacketType.Status) status = Project(() => Status(packet.Payload));
            else terminal = Project(() => Terminal(packet));
        }
        try { await write(); }
        catch
        {
            operations.Fail();
            throw;
        }
        if (operation is null || status is null && terminal is null) return;
        Record(() => new(TelemetryEndpoint.Receiver, connectionOrdinal, NowNs(),
            status is not null ? DirectTelemetryStage.Status : DirectTelemetryStage.Terminal,
            DirectTelemetryDirection.Outbound, DirectTelemetryPhase.WriteCompleted,
            DirectTelemetryProvenance.LocalGeneratedValidated, packet.Type switch
            {
                PacketType.Status => DirectTelemetryControlType.Status,
                PacketType.Stop => DirectTelemetryControlType.Stop,
                PacketType.SessionEnd => DirectTelemetryControlType.SessionEnd,
                PacketType.Error => DirectTelemetryControlType.Error,
                _ => throw new InvalidOperationException("Not a telemetry control write.")
            }, DirectTelemetryValidation.Valid, DirectTelemetryIssue.None, Status: status, Terminal: terminal));
    }

    public static DirectTelemetryStatusSnapshot Status(byte[] payload)
    {
        var batch = SessionTelemetryV2.Parse(payload, TelemetryEndpoint.Receiver, true);
        return new(SessionTelemetryV2.Version, batch.Sequence, batch.AtNs, batch.Final,
            batch.Dropped, batch.Coalesced, batch.Omitted, batch.Unsent,
            batch.Current.Count, batch.Events.Count, batch.FirstPressure is not null, batch.FirstFailure is not null);
    }

    public static DirectTelemetryTerminalSnapshot Terminal(Packet packet)
    {
        if (packet.Type is not (PacketType.Stop or PacketType.SessionEnd or PacketType.Error))
            throw new FormatException("Telemetry terminal requires STOP, SESSION_END or fatal ERROR.");
        var body = packet.Object();
        if (packet.Type == PacketType.Error && !JsonObject.Boolean(body, "fatal"))
            throw new FormatException("Telemetry ERROR must be fatal.");
        var parsed = TelemetryTerminal.Parse(body, true);
        var sequence = Absent<long>();
        if (body.TryGetProperty("finalSeq", out var value))
            sequence = value.ValueKind == JsonValueKind.Null
                ? new(DirectTelemetryFieldState.Null, DirectTelemetryJsonKind.Null, null)
                : value.ValueKind == JsonValueKind.String && parsed.FinalSequence is { } number
                    ? new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, number)
                    : throw new FormatException("Telemetry final sequence must be a positive decimal string or null.");
        DirectTelemetryField<bool> cleanup = body.TryGetProperty("cleanupSucceeded", out _)
            ? new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Boolean, parsed.CleanupSucceeded)
            : Absent<bool>();
        DirectTelemetryField<TelemetryFinalSkipReason> skip = body.TryGetProperty("finalSkipReason", out _)
            ? new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, parsed.FinalSkipReason)
            : Absent<TelemetryFinalSkipReason>();
        return new(sequence, cleanup, skip);
    }

    private static DirectTelemetryField<T> Absent<T>() where T : struct =>
        new(DirectTelemetryFieldState.Absent, DirectTelemetryJsonKind.Missing, null);

    public static long NowNs() =>
        (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency);

    // Called only after the production capability validator has returned successfully.
    public static DirectTelemetryCapabilitySnapshot Capability(JsonElement body, bool? selected)
    {
        if (!body.TryGetProperty("sessionTelemetry", out var capability))
            return GeneratedCapability(false, selected);
        var version = capability.GetProperty("version").GetInt32();
        var versionField = Integer(version);
        if (version != SessionTelemetryV2.Version)
            return new(DirectTelemetryCapabilityOutcome.UnsupportedVersion, versionField, default, default,
                DirectTelemetryJsonKind.Object, selected);
        var interval = capability.GetProperty("intervalMs").GetInt32();
        var bytes = capability.GetProperty("maxBatchBytes").GetInt32();
        return new(interval == SessionTelemetryV2.IntervalMs && bytes == SessionTelemetryV2.MaximumBatchBytes
                ? DirectTelemetryCapabilityOutcome.Supported : DirectTelemetryCapabilityOutcome.UnsupportedParameters,
            versionField, Integer(interval), Integer(bytes), DirectTelemetryJsonKind.Object, selected);
    }

    public static DirectTelemetryCapabilitySnapshot GeneratedCapability(bool included, bool? selected) =>
        included
            ? new(DirectTelemetryCapabilityOutcome.Supported, Integer(SessionTelemetryV2.Version),
                Integer(SessionTelemetryV2.IntervalMs), Integer(SessionTelemetryV2.MaximumBatchBytes),
                DirectTelemetryJsonKind.Object, selected)
            : new(DirectTelemetryCapabilityOutcome.Absent, default, default, default,
                DirectTelemetryJsonKind.Missing, selected);

    private static DirectTelemetryField<int> Integer(int value) =>
        new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Number, value);
}
