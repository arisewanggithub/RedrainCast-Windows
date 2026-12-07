using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RedrainCast.Send.Core;

public enum LiveTelemetryListenerEvent
{
    MalformedFrame, PeerIoFailure, ReadDeadline, WriteDeadline, ControlFailure, EndpointFailure, NetworkChanged
}

/// <summary>
/// Explicitly opted-in, unauthenticated plaintext telemetry endpoint. No discovery, paired capture,
/// rich records, wildcard binding, explicit VPN support or automatic rebinding is provided.
/// </summary>
public sealed class LiveTelemetryListener : IAsyncDisposable
{
    private readonly LiveTelemetryRegistry registry;
    private readonly LiveTelemetryRegistry.Permission permission;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource lifetime = new();
    private readonly object gate = new();
    private readonly bool monitorNetwork;
    private readonly IPAddress binding;
    private readonly Action<LiveTelemetryListenerEvent>? report;
    private readonly Func<Task>? beforeDelivery;
    private readonly long[] reportedAt = new long[Enum.GetValues<LiveTelemetryListenerEvent>().Length];
    private TcpClient? peer;
    private int stopped;
    private int disposed;
    private readonly string clockId = Guid.NewGuid().ToString("N");

    public IPEndPoint Endpoint { get; }
    public Task Completion { get; }
    public bool IsRunning => Volatile.Read(ref stopped) == 0 && !Completion.IsCompleted;

    private LiveTelemetryListener(LiveTelemetryRegistry registry, IPAddress address, bool consent, bool loopback,
        Action<LiveTelemetryListenerEvent>? report, CaptureSettings? diagnosticConsentSettings,
        Func<Task>? beforeDelivery = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(address);
        if (!consent) throw new InvalidOperationException("Explicit local consent is required.");
        if (loopback ? !IPAddress.IsLoopback(address) : !Eligible(address))
            throw new ArgumentException("The selected interface is not an eligible private IPv4 address.", nameof(address));
        this.registry = registry;
        this.report = report;
        this.beforeDelivery = beforeDelivery;
        binding = address;
        monitorNetwork = !loopback;
        permission = registry.Enable(diagnosticConsentSettings?.AllowRemoteLiveDiagnostics == true);
        listener = new TcpListener(address, 0);
        try
        {
            listener.Server.ExclusiveAddressUse = true;
            listener.Start(1);
            Endpoint = (IPEndPoint)listener.LocalEndpoint;
            if (monitorNetwork)
            {
                NetworkChange.NetworkAddressChanged += NetworkChanged;
                NetworkChange.NetworkAvailabilityChanged += NetworkAvailabilityChanged;
                if (!Eligible(address)) throw new InvalidOperationException("The selected interface changed.");
            }
            Completion = RunAsync();
        }
        catch
        {
            Stop();
            lifetime.Dispose();
            throw;
        }
    }

    public static LiveTelemetryListener Start(LiveTelemetryRegistry registry, IPAddress address, bool consent,
        Action<LiveTelemetryListenerEvent>? report = null, CaptureSettings? diagnosticConsentSettings = null) =>
        new(registry, address, consent, false, report, diagnosticConsentSettings);

    public static LiveTelemetryListener StartLoopback(LiveTelemetryRegistry registry, bool consent,
        Action<LiveTelemetryListenerEvent>? report = null, CaptureSettings? diagnosticConsentSettings = null) =>
        new(registry, IPAddress.Loopback, consent, true, report, diagnosticConsentSettings);

    internal static LiveTelemetryListener StartLoopbackForTest(LiveTelemetryRegistry registry,
        Action<LiveTelemetryListenerEvent>? report, Func<Task> beforeDelivery) =>
        new(registry, IPAddress.Loopback, true, true, report, null, beforeDelivery);

    public static IReadOnlyList<IPAddress> EligibleAddresses()
    {
        var counts = new Dictionary<IPAddress, int>();
        var candidates = new HashSet<IPAddress>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var entry in adapter.GetIPProperties().UnicastAddresses)
            {
                var address = entry.Address;
                if (address.AddressFamily != AddressFamily.InterNetwork || !Private(address)) continue;
                counts.TryGetValue(address, out var count);
                counts[address] = count + 1;
                if (adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                    candidates.Add(address);
            }
        }
        return counts.Where(item => item.Value == 1 && candidates.Contains(item.Key)).Select(item => item.Key)
            .OrderBy(address => address.ToString(), StringComparer.Ordinal).ToArray();
    }

    private static bool Eligible(IPAddress address) => EligibleAddresses().Contains(address);
    private static bool Private(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168;
    }

    private void NetworkChanged(object? sender, EventArgs args) => StopForNetworkChange();
    private void NetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => StopForNetworkChange();

    private void StopForNetworkChange()
    {
        if (Volatile.Read(ref stopped) != 0) return;
        Stop();
        Report(LiveTelemetryListenerEvent.NetworkChanged);
    }

    private void Report(LiveTelemetryListenerEvent value)
    {
        if (report is null) return;
        var index = (int)value;
        var now = Stopwatch.GetTimestamp();
        while (true)
        {
            var previous = Volatile.Read(ref reportedAt[index]);
            if (previous != 0 && now - previous < Stopwatch.Frequency) return;
            if (Interlocked.CompareExchange(ref reportedAt[index], now, previous) == previous) break;
        }
        try { report(value); }
        catch (Exception) { Trace.TraceError("Live telemetry diagnostic callback failed."); }
    }

    private async Task RunAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var accepted = await listener.AcceptTcpClientAsync(lifetime.Token).ConfigureAwait(false);
                lock (gate)
                {
                    if (Volatile.Read(ref stopped) != 0) { accepted.Dispose(); break; }
                    peer = accepted;
                }
                try { await ServeAsync(accepted, lifetime.Token).ConfigureAwait(false); }
                finally
                {
                    accepted.Dispose();
                    lock (gate) if (ReferenceEquals(peer, accepted)) peer = null;
                }
            }
        }
        catch (Exception error) when (lifetime.IsCancellationRequested &&
            error is OperationCanceledException or ObjectDisposedException or SocketException) { }
        catch
        {
            Report(LiveTelemetryListenerEvent.EndpointFailure);
            throw;
        }
        finally { Stop(); }
    }

    private async Task ServeAsync(TcpClient accepted, CancellationToken token)
    {
        try
        {
            accepted.NoDelay = true;
            using var stream = accepted.GetStream();
            var reader = new LiveDiagnosticLineReader(stream);
            var control = new LiveTelemetryControl(registry, clockId, NowNs, monitorNetwork ? "lan" : "loopback");
            using var hello = CancellationTokenSource.CreateLinkedTokenSource(token);
            hello.CancelAfter(TimeSpan.FromSeconds(5));
            while (!token.IsCancellationRequested)
            {
                var readToken = control.Ready ? token : hello.Token;
                byte[]? line;
                try
                {
                    line = await reader.ReadAsync(readToken, control.Ready ? TimeSpan.FromSeconds(5) : null)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    Report(LiveTelemetryListenerEvent.ReadDeadline);
                    return;
                }
                if (line is null) return;
                if (!NetworkCurrent()) { StopForNetworkChange(); return; }
                byte[] response;
                try { response = control.Handle(line); }
                catch (IOException) { Report(LiveTelemetryListenerEvent.ControlFailure); return; }
                if (control.RequiresCurrentDelivery && !control.DeliveryCurrent) return;
                if (!NetworkCurrent()) { StopForNetworkChange(); return; }
                if (control.RequiresCurrentDelivery && beforeDelivery is not null)
                    await beforeDelivery().ConfigureAwait(false);
                using var write = CancellationTokenSource.CreateLinkedTokenSource(readToken);
                write.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    if (!registry.TryStartWrite(permission, control.DeliverySession, stream, response, write.Token,
                            out var pending)) return;
                    await pending.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    Report(LiveTelemetryListenerEvent.WriteDeadline);
                    return;
                }
                if (control.Ready) hello.CancelAfter(Timeout.InfiniteTimeSpan);
                if (control.Closing) return;
            }
        }
        catch (Exception error) when (token.IsCancellationRequested &&
            error is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        catch (FormatException) { Report(LiveTelemetryListenerEvent.MalformedFrame); }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            Report(LiveTelemetryListenerEvent.PeerIoFailure);
        }
        catch (InvalidOperationException) { Report(LiveTelemetryListenerEvent.ControlFailure); }
    }

    private static long NowNs() => checked((long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency));

    private bool NetworkCurrent()
    {
        if (!monitorNetwork) return true;
        try { return Eligible(binding); }
        catch (Exception error) when (error is NetworkInformationException or SocketException or
            System.Security.SecurityException or PlatformNotSupportedException or InvalidOperationException) { return false; }
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        registry.Revoke(permission);
        if (monitorNetwork)
        {
            NetworkChange.NetworkAddressChanged -= NetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= NetworkAvailabilityChanged;
        }
        lifetime.Cancel();
        listener.Stop();
        lock (gate) peer?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        await Completion.ConfigureAwait(false);
        if (Interlocked.Exchange(ref disposed, 1) == 0) lifetime.Dispose();
    }
}
