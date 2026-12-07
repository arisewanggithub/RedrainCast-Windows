namespace RedrainCast.Send.Core;

/// <summary>
/// App-private, bounded report-revision persistence. Call on a storage worker, never a media or
/// control thread. Errors propagate to that worker's diagnostic owner; nothing is uploaded.
/// </summary>
public sealed class TelemetryFailureReportStore
{
    public const int MaximumReports = 8;
    public const int MaximumReportBytes = 2 * 1024 * 1024;
    public static readonly TimeSpan MaximumAge = TimeSpan.FromDays(7);
    private readonly string directory;
    private readonly Func<DateTime> utcNow;
    private static readonly object Gate = new();

    public TelemetryFailureReportStore(string privateDirectory, Func<DateTime>? utcNow = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(privateDirectory);
        directory = Path.GetFullPath(privateDirectory);
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public static TelemetryFailureReportStore ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RedrainCast", "telemetry-reports"));

    public Guid? Persist(ReceiverTelemetryIntake intake, long nowNs)
    {
        ArgumentNullException.ThrowIfNull(intake);
        var snapshot = intake.FinishSnapshot(nowNs);
        return snapshot is null ? null : Persist(snapshot);
    }

    public Guid Persist(TelemetryReportSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (Gate)
        {
            Directory.CreateDirectory(directory);
            var now = utcNow();
            var id = snapshot.ReportId;
            Prune(now, MaximumReports, id);
            var destination = Path.Combine(directory, Name(id));
            if (File.Exists(destination))
            {
                using var input = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length > MaximumReportBytes) throw new IOException("Telemetry report exceeds its byte bound.");
                var bytes = new byte[checked((int)input.Length)];
                input.ReadExactly(bytes);
                using var document = System.Text.Json.JsonDocument.Parse(bytes);
                var root = document.RootElement;
                if (!root.TryGetProperty("revision", out var previous) || !previous.TryGetInt32(out var revision) ||
                    revision is < 0 or > 2)
                    throw new FormatException("Invalid stored telemetry revision.");
                if (revision == snapshot.Revision && bytes.AsSpan().SequenceEqual(snapshot.Payload))
                    return id;
                if (revision >= snapshot.Revision)
                    throw new InvalidOperationException("Telemetry report revisions must advance.");
            }
            var temporary = destination + ".new";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(snapshot.Payload);
                    file.Flush(flushToDisk: true);
                }
                File.SetLastWriteTimeUtc(temporary, now);
                Prune(now, MaximumReports - 1, id);
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            return id;
        }
    }

    public IReadOnlyList<Guid> List()
    {
        lock (Gate)
        {
            if (!Directory.Exists(directory)) return Array.Empty<Guid>();
            Prune(utcNow(), MaximumReports);
            return OwnedFiles().OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => Guid.ParseExact(file.Name[9..^5], "N")).ToArray();
        }
    }

    public byte[] Read(Guid id)
    {
        lock (Gate)
        {
            if (Directory.Exists(directory)) Prune(utcNow(), MaximumReports);
            using var input = new FileStream(Path.Combine(directory, Name(id)), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > MaximumReportBytes) throw new IOException("Telemetry report exceeds its byte bound.");
            var payload = new byte[checked((int)input.Length)];
            input.ReadExactly(payload);
            return payload;
        }
    }

    public void Clear()
    {
        lock (Gate)
        {
            if (!Directory.Exists(directory)) return;
            foreach (var file in OwnedFiles()) file.Delete();
        }
    }

    private void Prune(DateTime now, int maximum, Guid? protectedId = null)
    {
        var files = OwnedFiles().OrderByDescending(file => file.LastWriteTimeUtc).ToArray();
        var retained = 0;
        foreach (var file in files)
        {
            if (protectedId is { } id && file.Name == Name(id)) continue;
            if (now - file.LastWriteTimeUtc > MaximumAge || file.Length > MaximumReportBytes || retained >= maximum)
                file.Delete();
            else retained++;
        }
    }

    private IEnumerable<FileInfo> OwnedFiles() => new DirectoryInfo(directory).EnumerateFiles("incident-*.json")
        .Where(file => file.Name.Length == 46 && Guid.TryParseExact(file.Name[9..^5], "N", out _) &&
            (file.Attributes & FileAttributes.ReparsePoint) == 0);

    private static string Name(Guid id) => $"incident-{id:N}.json";
}
