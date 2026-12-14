using System.ComponentModel;
using System.Globalization;
using System.Net.Sockets;
using RedrainCast.Send.Core;

namespace RedrainCast.Core;

public enum OutgoingPhase { Connecting, Casting, Stopping }

public sealed record OutgoingCast(ReceiverEndpoint Target, OutgoingPhase Phase = OutgoingPhase.Connecting,
    string Parameters = "", string Encoder = "", string Notice = "", string ReceiverOptionNotice = "")
{
    public string? NoticeKey { get; init; }
    public string? ReceiverOptionKey { get; init; }
    public OutgoingCast ApplyStatus(string status)
    {
        if (status == "Stopping") return this with { Phase = OutgoingPhase.Stopping, Notice = "", NoticeKey = null };
        if (Phase == OutgoingPhase.Stopping) return this;
        if (status.StartsWith("Receiver option unavailable: ", StringComparison.Ordinal))
        {
            var key = status == "Receiver option unavailable: Playback statistics require a compatible receiver; casting continues without the overlay."
                ? "PlaybackOptionUnavailable" : null;
            return this with { Notice = status, ReceiverOptionNotice = status, NoticeKey = key, ReceiverOptionKey = key };
        }
        return status == "Streaming" ? this with { Phase = OutgoingPhase.Casting, Notice = ReceiverOptionNotice,
            NoticeKey = ReceiverOptionKey } :
            this with { Notice = status == "Connecting" ? "" : status, NoticeKey = status switch
            {
                "Preparing capture" => "PreparingCapture", "Initializing capture" => "InitializingCapture",
                "Negotiating" => "Negotiating", _ => null
            }};
    }
}

public sealed record ReceiverAddressChoice(string Label, ReceiverCandidate? Candidate);

public sealed record ReceiverRow : INotifyPropertyChanged
{
    public ReceiverRow(ReceiverEndpoint Endpoint, bool IsActive, bool CanAct, string Status, string ActionLabel,
        string Parameters = "", string Encoder = "", string Notice = "", string? AccessibleAction = null)
    {
        this.Endpoint = Endpoint;
        this.IsActive = IsActive;
        this.CanAct = CanAct;
        this.Status = Status;
        this.ActionLabel = ActionLabel;
        this.Parameters = Parameters;
        this.Encoder = Encoder;
        this.Notice = Notice;
        this.AccessibleAction = AccessibleAction;
        IdentityLabel = Endpoint.InstanceId ?? "";
    }

    public ReceiverEndpoint Endpoint { get; private set; }
    public bool IsActive { get; private set; }
    public bool CanAct { get; private set; }
    public string Status { get; private set; }
    public string ActionLabel { get; private set; }
    public string Parameters { get; private set; }
    public string Encoder { get; private set; }
    public string Notice { get; private set; }
    public string? AccessibleAction { get; internal set; }
    public ReceiverGroup? Group { get; private set; }
    public string CardKey => Group?.InstanceId ?? Endpoint.InstanceId ?? Endpoint.Key;
    public string Name => Endpoint.Name;
    public string IdentityLabel { get; private set; } = "";
    public string DisplayAddress => EndpointText.Format(Endpoint.Address, Endpoint.Port);
    public string ActionHelp => AccessibleAction ?? $"{ActionLabel}: {Name}";
    public IReadOnlyList<ReceiverAddressChoice> AddressChoices { get; private set; } = [];
    public bool ShowAddressSelector => !IsActive && AddressChoices.Count > 2;
    public bool ShowAddressText => !ShowAddressSelector;
    public bool CanSelectAddress => !IsActive && CanAct;
    private ReceiverAddressChoice? selectedAddress;
    public ReceiverAddressChoice? SelectedAddress
    {
        get => selectedAddress;
        set
        {
            if (IsActive || value is null || !AddressChoices.Contains(value) || selectedAddress == value) return;
            selectedAddress = value;
            PropertyChanged?.Invoke(this, new(nameof(SelectedAddress)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    public void UpdateFrom(ReceiverRow row)
    {
        if (CardKey != row.CardKey) throw new ArgumentException("Cannot change receiver card identity.", nameof(row));
        Endpoint = row.Endpoint;
        IsActive = row.IsActive;
        CanAct = row.CanAct;
        Status = row.Status;
        ActionLabel = row.ActionLabel;
        Parameters = row.Parameters;
        Encoder = row.Encoder;
        Notice = row.Notice;
        AccessibleAction = row.AccessibleAction;
        Group = row.Group;
        IdentityLabel = row.IdentityLabel;
        // SeenAt refreshes must not replace ComboBox items or steal keyboard focus.
        if (!AddressChoices.Select(choice => (choice.Label, choice.Candidate?.Endpoint, choice.Candidate?.Context))
            .SequenceEqual(row.AddressChoices.Select(choice => (choice.Label, choice.Candidate?.Endpoint, choice.Candidate?.Context))))
        {
            var selected = selectedAddress?.Candidate;
            AddressChoices = row.AddressChoices;
            selectedAddress = AddressChoices.FirstOrDefault(choice => selected is not null &&
                choice.Candidate is not null && choice.Candidate.Matches(selected)) ?? AddressChoices.FirstOrDefault();
        }
        PropertyChanged?.Invoke(this, new(null));
    }

    internal void SetGroup(ReceiverGroup group, string identityLabel, string automatic, string addressFormat)
    {
        Group = group;
        IdentityLabel = identityLabel;
        string Label(string address) => string.Format(CultureInfo.CurrentCulture, addressFormat, address);
        string DisplayEndpoint(ReceiverEndpoint endpoint) => endpoint.Address.IsIPv6LinkLocal
            ? EndpointText.FormatLocalAddress(endpoint.Address, endpoint.Port)
            : EndpointText.Format(endpoint.Address, endpoint.Port);
        AddressChoices = new[] { new ReceiverAddressChoice(Label(automatic), null) }.Concat(group.Endpoints.Select(candidate =>
            new ReceiverAddressChoice(Label(group.Endpoints.Count(other => candidate.Endpoint.Address.IsIPv6LinkLocal
                    ? DisplayEndpoint(other.Endpoint) == DisplayEndpoint(candidate.Endpoint)
                    : other.Endpoint.Key == candidate.Endpoint.Key) > 1
                ? $"{DisplayEndpoint(candidate.Endpoint)} - {candidate.Context.InterfaceName} ({candidate.Context.InterfaceIndex}) - {candidate.Context.NetworkId}"
                : DisplayEndpoint(candidate.Endpoint)), candidate))).ToArray();
        selectedAddress = AddressChoices[0];
    }
}

public static class ReceiverRows
{
    public static ReceiverRow[] CreateGroups(IEnumerable<ReceiverGroup> nearby, OutgoingCast? active, bool canSend,
        Func<string, string>? localize = null, Func<string, string, string>? actionHelp = null)
    {
        string L(string key) => (localize ?? EnglishCatalog.Get)(key);
        var groups = nearby.DistinctBy(group => group.InstanceId).Where(group => group.Endpoints.Count != 0)
            .Select(group => group with
            {
                Endpoints = group.Endpoints.OrderBy(candidate =>
                    candidate.Endpoint.Address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                    .ThenBy(candidate => candidate.Endpoint.Address.ToString(), StringComparer.Ordinal)
                    .ThenBy(candidate => candidate.Context.NetworkId, StringComparer.Ordinal)
                    .ThenBy(candidate => candidate.Context.InterfaceIndex).ToArray()
            }).ToArray();
        if (active is not null && active.Target.InstanceId is null)
        {
            bool MatchesActive(ReceiverCandidate candidate) =>
                candidate.Endpoint.Address.Equals(active.Target.Address) && candidate.Endpoint.Port == active.Target.Port;
            var claims = groups.Where(group => group.Endpoints.Any(MatchesActive)).ToArray();
            // Hide only the overlapping address, without assigning discovery identity to a manual cast.
            if (claims.Length == 1)
                groups = groups.Select(group => group.InstanceId == claims[0].InstanceId
                    ? group with { Endpoints = group.Endpoints.Where(candidate => !MatchesActive(candidate)).ToArray() }
                    : group).Where(group => group.Endpoints.Count != 0).ToArray();
        }
        var rows = new List<ReceiverRow>();
        var activeGroup = groups.FirstOrDefault(group => group.InstanceId == active?.Target.InstanceId);
        if (active is not null)
        {
            var row = Create([], active, canSend, localize, actionHelp)[0];
            if (activeGroup is not null) row.SetGroup(activeGroup, activeGroup.InstanceId, L("Auto"), L("AddressChoice"));
            rows.Add(row);
        }
        foreach (var group in groups.Where(group => group.InstanceId != active?.Target.InstanceId))
        {
            var endpoint = group.Endpoints[0].Endpoint with
            {
                Name = group.Name, Busy = group.Busy, InstanceId = group.InstanceId, Capabilities = group.Capabilities
            };
            var row = Create([endpoint], null, active is null && canSend, localize, actionHelp)[0];
            row.SetGroup(group, group.InstanceId, L("Auto"), L("AddressChoice"));
            rows.Add(row);
        }
        return rows.ToArray();
    }

    public static ReceiverRow[] Create(IEnumerable<ReceiverEndpoint> nearby, OutgoingCast? active, bool canSend,
        Func<string, string>? localize = null, Func<string, string, string>? actionHelp = null)
    {
        string L(string key) => (localize ?? EnglishCatalog.Get)(key);
        ReceiverRow Accessible(ReceiverRow row)
        {
            row.AccessibleAction = actionHelp?.Invoke(row.ActionLabel, row.Name);
            return row;
        }
        var rows = new List<ReceiverRow>();
        if (active is not null)
        {
            var status = active.Phase switch
            {
                OutgoingPhase.Connecting => L("Connecting"),
                OutgoingPhase.Casting => L("Casting"),
                OutgoingPhase.Stopping => L("Stopping"),
                _ => throw new ArgumentOutOfRangeException(nameof(active))
            };
            rows.Add(Accessible(new(active.Target, true, active.Phase != OutgoingPhase.Stopping, status,
                L(active.Phase == OutgoingPhase.Connecting ? "Cancel" : "Stop"),
                active.Parameters, active.Encoder, active.Notice)));
        }
        rows.AddRange(nearby.DistinctBy(endpoint => endpoint.Key)
            .Where(endpoint => endpoint.Key != active?.Target.Key)
            .Select(endpoint => Accessible(new ReceiverRow(endpoint, false, active is null && canSend && !endpoint.Busy,
                L(endpoint.Busy ? "Busy" : "Available"), L("Send")))));
        return rows.ToArray();
    }
}
