using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public sealed record DiscoveryContext(string NetworkId, int InterfaceIndex, string InterfaceName = "", long Generation = 0);

/// <param name="SeenAt">Wall-clock display metadata only; expiry uses the directory's monotonic clock.</param>
public sealed record ReceiverCandidate(ReceiverEndpoint Endpoint, DiscoveryContext Context, DateTimeOffset SeenAt)
{
    public bool Matches(ReceiverCandidate other) =>
        Endpoint.Address.Equals(other.Endpoint.Address) && Endpoint.Port == other.Endpoint.Port &&
        Context == other.Context;
}

public sealed record ReceiverGroup(string InstanceId, string Name, bool Busy,
    HdrReceiverCapabilities? Capabilities, IReadOnlyList<ReceiverCandidate> Endpoints);

/// <summary>Only packet sources become candidates; advertised addresses prove source membership, not reachability.</summary>
public sealed class ReceiverDirectory
{
    public static readonly TimeSpan EndpointTtl = TimeSpan.FromSeconds(5);
    private readonly string? ownInstanceId;
    private readonly TimeProvider clock;
    private readonly Dictionary<string, Entry> receivers = [];
    private HashSet<DiscoveryContext>? activeContexts;

    private sealed class Entry
    {
        public readonly Dictionary<(IPAddress Address, DiscoveryContext Context), Observation> Endpoints = [];
    }

    private sealed record Observation(ReceiverCandidate Candidate, long Timestamp);

    public ReceiverDirectory(string? ownInstanceId = null, TimeProvider? timeProvider = null)
    {
        clock = timeProvider ?? TimeProvider.System;
        if (ownInstanceId is not null)
            this.ownInstanceId = ParseIdentity(ownInstanceId);
    }

    public bool Observe(ReadOnlySpan<byte> payload, IPAddress source, DiscoveryContext context, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(context.NetworkId);
        ArgumentOutOfRangeException.ThrowIfNegative(context.InterfaceIndex);
        var endpoint = Decode(payload, source);
        if (endpoint is null || endpoint.InstanceId == ownInstanceId) return false;
        endpoint = endpoint with { NetworkKey = context.NetworkId, InterfaceName = context.InterfaceName };
        if (source.IsIPv6LinkLocal)
        {
            if (context.InterfaceIndex == 0) throw new ProtocolException("Link-local discovery requires an ingress interface.");
            endpoint = endpoint with { Address = new IPAddress(source.GetAddressBytes(), context.InterfaceIndex) };
        }
        lock (receivers)
        {
            if (activeContexts is not null && !activeContexts.Contains(context)) return false;
            Expire();
            var id = endpoint.InstanceId!;
            if (!receivers.TryGetValue(id, out var entry))
            {
                if (receivers.Count >= 64) throw new ProtocolException("Discovery receiver limit exceeded.");
                entry = new();
            }
            var key = (endpoint.Address, context);
            if (!entry.Endpoints.ContainsKey(key) && entry.Endpoints.Count >= 16)
                throw new ProtocolException("Discovery endpoint limit exceeded.");
            entry.Endpoints[key] = new(new(endpoint, context, now), clock.GetTimestamp());
            receivers[id] = entry;
            return true;
        }
    }

    public IReadOnlyList<ReceiverGroup> Snapshot(DateTimeOffset now)
    {
        lock (receivers)
        {
            Expire();
            return receivers.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item =>
            {
                var metadata = item.Value.Endpoints.Values.MaxBy(observation => observation.Timestamp)!.Candidate.Endpoint;
                var endpoints = item.Value.Endpoints.Values.Select(observation => observation.Candidate)
                    .OrderBy(candidate => candidate.Endpoint.Address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                    .ThenBy(candidate => candidate.Endpoint.Address.ToString(), StringComparer.Ordinal)
                    .ThenBy(candidate => candidate.Context.NetworkId, StringComparer.Ordinal)
                    .ThenBy(candidate => candidate.Context.InterfaceIndex)
                    .ToArray();
                return new ReceiverGroup(item.Key, metadata.Name, metadata.Busy, metadata.Capabilities,
                    Array.AsReadOnly(endpoints));
            }).ToArray();
        }
    }

    public bool IsCurrentAvailable(string instanceId, ReceiverCandidate candidate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentNullException.ThrowIfNull(candidate);
        lock (receivers)
        {
            Expire();
            if (!receivers.TryGetValue(instanceId, out var entry) ||
                !entry.Endpoints.TryGetValue((candidate.Endpoint.Address, candidate.Context), out var observation) ||
                !observation.Candidate.Matches(candidate) || observation.Candidate.Endpoint.Busy ||
                entry.Endpoints.Values.MaxBy(item => item.Timestamp)!.Candidate.Endpoint.Busy)
                return false;
            return !receivers.Any(item => item.Key != instanceId &&
                item.Value.Endpoints.TryGetValue((candidate.Endpoint.Address, candidate.Context), out var other) &&
                other.Candidate.Endpoint.Port == candidate.Endpoint.Port);
        }
    }

    public void RemoveContext(DiscoveryContext context)
    {
        lock (receivers)
        {
            activeContexts ??= receivers.Values.SelectMany(entry => entry.Endpoints.Keys.Select(key => key.Context)).ToHashSet();
            activeContexts.Remove(context);
            foreach (var entry in receivers.Values)
                foreach (var key in entry.Endpoints.Keys.Where(key => key.Context == context).ToArray())
                    entry.Endpoints.Remove(key);
            RemoveEmpty();
        }
    }

    internal void UpdateContexts(IEnumerable<DiscoveryContext> contexts)
    {
        lock (receivers)
        {
            activeContexts = contexts.ToHashSet();
            foreach (var entry in receivers.Values)
                foreach (var key in entry.Endpoints.Keys.Where(key => !activeContexts.Contains(key.Context)).ToArray())
                    entry.Endpoints.Remove(key);
            RemoveEmpty();
        }
    }

    private void Expire()
    {
        var timestamp = clock.GetTimestamp();
        foreach (var entry in receivers.Values)
            foreach (var key in entry.Endpoints.Where(item =>
                         clock.GetElapsedTime(item.Value.Timestamp, timestamp) >= EndpointTtl)
                         .Select(item => item.Key).ToArray())
                entry.Endpoints.Remove(key);
        RemoveEmpty();
    }

    private void RemoveEmpty()
    {
        foreach (var id in receivers.Where(item => item.Value.Endpoints.Count == 0).Select(item => item.Key).ToArray())
            receivers.Remove(id);
    }

    private static ReceiverEndpoint? Decode(ReadOnlySpan<byte> payload, IPAddress source)
    {
        if (payload.Length > 1024) throw new ProtocolException("Discovery packet exceeds 1024 bytes.");
        var json = StrictJson.Parse(payload);
        if (StrictJson.String(json, "protocol", 32) != "screencopy" ||
            StrictJson.Integer(json, "version") != Wire.Version) return null;
        var name = StrictJson.String(json, "name", 80);
        var port = StrictJson.Integer(json, "port");
        var state = StrictJson.String(json, "state", 16);
        if (string.IsNullOrWhiteSpace(name) || port is < 1 or > 65535 || state is not ("available" or "busy"))
            throw new ProtocolException("Invalid discovery fields.");
        var identity = ParseIdentity(StrictJson.String(json, "instanceId", 36));
        if (!json.TryGetProperty("addresses", out var values) || values.ValueKind != JsonValueKind.Array ||
            values.GetArrayLength() is < 1 or > 16)
            throw new ProtocolException("Discovery requires 1 to 16 addresses.");
        var member = false;
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || !TryAddress(value.GetString()!, out var address))
                throw new ProtocolException("Discovery addresses must be zone-free IP literals.");
            member |= address!.GetAddressBytes().AsSpan().SequenceEqual(source.GetAddressBytes());
        }
        if (!member) throw new ProtocolException("Discovery source is not in the advertised address list.");
        HdrReceiverCapabilities? capabilities = null;
        if (json.TryGetProperty("receiveCapabilities", out _))
        {
            try { capabilities = HdrVideoProtocol.Capabilities(json); }
            catch (FormatException error) { throw new ProtocolException(error.Message); }
        }
        return new(source, port, name, state == "busy", identity, capabilities);
    }

    private static string ParseIdentity(string value)
    {
        if (!Guid.TryParseExact(value, "N", out var identity) && !Guid.TryParseExact(value, "D", out identity))
            throw new ProtocolException("Discovery instance ID must use N or D GUID format.");
        return identity.ToString("N");
    }

    private static bool TryAddress(string value, out IPAddress? address)
    {
        address = null;
        if (value.Length == 0 || value.Contains('%') || value.Any(char.IsWhiteSpace)) return false;
        if (value.Contains(':'))
            return value.All(character => char.IsAsciiHexDigit(character) || character is ':' or '.') &&
                IPAddress.TryParse(value, out address) && address.AddressFamily == AddressFamily.InterNetworkV6;
        var parts = value.Split('.');
        if (parts.Length != 4) return false;
        var octets = new byte[4];
        for (var index = 0; index < parts.Length; ++index)
        {
            var part = parts[index];
            if (part.Length is < 1 or > 3 || !part.All(char.IsAsciiDigit) ||
                !byte.TryParse(part, out octets[index])) return false;
        }
        address = new IPAddress(octets);
        return true;
    }
}
