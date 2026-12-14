using System.Net;
using RedrainCast.App;
using RedrainCast.Core;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Tests;

public sealed class ReceiverRowsTests
{
    [Theory]
    [InlineData("fd00::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fe80::1%12", true)]
    [InlineData("fe80::1%13", false)]
    [InlineData("fe80::2", false)]
    public void LocalSelfCheckRetainsHiddenAddressesAndRespectsExplicitLinkLocalScope(string value, bool expected)
    {
        IPAddress[] local = [IPAddress.Parse("fd00::1"), IPAddress.Parse("fe80::1%12")];
        Assert.Equal(expected, ManualDestinationCheck.IsLocalAddress(IPAddress.Parse(value), local));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ManualPickerRefreshKeepsOriginalTargetAndConflictingCards(int claims)
    {
        var target = EndpointText.Parse("192.0.2.1:27184");
        var candidate = Candidate("192.0.2.1");
        var groups = Enumerable.Range(0, claims).Select(index =>
            Group($"claim-{index}", candidate with
            {
                Endpoint = candidate.Endpoint with { InstanceId = $"claim-{index}", Name = $"Claim {index}" }
            })).ToArray();
        var discovered = groups.SelectMany(group => group.Endpoints.Select(item => item.Endpoint)).ToArray();

        Assert.Null(ManualDestinationCheck.RejectionKey(target, discovered, _ => false));
        var active = new OutgoingCast(target);
        var rows = ReceiverRows.CreateGroups(groups, active, false);

        Assert.Same(target, rows[0].Endpoint);
        Assert.Null(rows[0].Endpoint.InstanceId);
        Assert.Equal(target.Key, rows[0].CardKey);
        Assert.Null(rows[0].Group);
        Assert.Equal(claims == 2 ? 3 : 1, rows.Length);
        if (claims == 2)
            Assert.Equal(new[] { target.Key, "claim-0", "claim-1" }, rows.Select(row => row.CardKey));
        var retained = Assert.Single(ReceiverRows.CreateGroups([], active, false));
        Assert.Same(target, retained.Endpoint);
        Assert.True(retained.CanAct);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ManualPickerRefreshVetoesEveryBusyOrSelfClaimRegardlessOfOrder(bool self, bool reverse)
    {
        var target = EndpointText.Parse("192.0.2.1:27184");
        var available = target with { InstanceId = "available" };
        var rejected = target with { Busy = !self, InstanceId = self ? "self" : "busy" };
        ReceiverEndpoint[] discovered = reverse ? [rejected, available] : [available, rejected];

        var key = ManualDestinationCheck.RejectionKey(target, discovered, endpoint => endpoint.InstanceId == "self");

        Assert.Equal(self ? "ChooseOtherDevice" : "ReceiverBusy", key);
        Assert.Null(target.InstanceId);
    }

    [Theory]
    [InlineData("[2001:0db8:0:0:0:0:0:1]:27184", "2001:db8::1", 27184, true)]
    [InlineData("[fe80::1%3]:27184", "fe80::1%3", 27184, true)]
    [InlineData("[fe80::1%3]:27184", "fe80::1%4", 27184, false)]
    [InlineData("[fe80::1]:27184", "fe80::1%3", 27184, true)]
    [InlineData("[fe80::1]:27184", "fe80::1%4", 27184, true)]
    [InlineData("[fe80::1]:27184", "fe80::1", 27184, true)]
    [InlineData("[fe80::1%3]:27184", "fe80::1", 27184, false)]
    [InlineData("[fe80::1]:27184", "fe80::1%3", 27185, false)]
    [InlineData("[fe80::1]:27184", "fe80::2%3", 27184, false)]
    [InlineData("[2001:db8::1]:27184", "2001:db8::1%3", 27184, false)]
    [InlineData("192.0.2.1:27184", "::ffff:192.0.2.1", 27184, false)]
    [InlineData("192.0.2.1:27184", "192.0.2.1", 27185, false)]
    [InlineData("192.0.2.1:27184", "192.0.2.2", 27184, false)]
    public void ManualPickerRefreshUsesExplicitScopeOrUnscopedLinkLocalBytesAndExactPort(
        string manual, string address, int port, bool matches)
    {
        var target = EndpointText.Parse(manual);
        var claim = new ReceiverEndpoint(IPAddress.Parse(address), port, "Claim", true, "claim");

        Assert.Equal(matches ? "ReceiverBusy" : null,
            ManualDestinationCheck.RejectionKey(target, [claim], _ => false));
        Assert.Equal(matches ? "ChooseOtherDevice" : null,
            ManualDestinationCheck.RejectionKey(target, [claim with { Busy = false }],
                endpoint => endpoint.InstanceId == "claim"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CopiedLinkLocalPickerRefreshVetoesBusyOrSelfAcrossInterfacesWithoutChangingTarget(bool self, bool reverse)
    {
        var target = EndpointText.Parse(EndpointText.FormatLocalAddress(IPAddress.Parse("fe80::1%12"), 27184, false));
        var available = new ReceiverEndpoint(IPAddress.Parse("fe80::1%3"), 27184, "Available", false, "available");
        var rejected = available with
        {
            Address = IPAddress.Parse("fe80::1%4"), Busy = !self, InstanceId = self ? "self" : "busy"
        };
        ReceiverEndpoint[] discovered = reverse ? [rejected, available] : [available, rejected];

        Assert.Equal(self ? "ChooseOtherDevice" : "ReceiverBusy",
            ManualDestinationCheck.RejectionKey(target, discovered, endpoint => endpoint.InstanceId == "self"));
        Assert.Equal(0, target.Address.ScopeId);
        Assert.Null(target.InstanceId);
        Assert.Null(target.NetworkKey);
        Assert.False(target.Busy);
        Assert.Null(ManualDestinationCheck.RejectionKey(target, [available], _ => false));
        Assert.Null(ManualDestinationCheck.RejectionKey(target, [], _ => false));
    }

    [Theory]
    [InlineData("[fe80::1]:27184", 27184, true)]
    [InlineData("[fe80::1%3]:27184", 27184, true)]
    [InlineData("[fe80::1%4]:27184", 27184, false)]
    [InlineData("[fe80::1]:27185", 27184, false)]
    [InlineData("[fe80::2]:27184", 27184, false)]
    public void ManualLinkLocalSelfVetoUsesLocalScopeAndReceiverPort(string manual, int receiverPort, bool self)
    {
        var target = EndpointText.Parse(manual);
        IPAddress[] local = [IPAddress.Parse("fe80::1%3")];

        Assert.Equal(self ? "ChooseOtherDevice" : null,
            ManualDestinationCheck.RejectionKey(target, [], endpoint =>
                endpoint.Port == receiverPort && ManualDestinationCheck.IsLocalAddress(endpoint.Address, local)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualPickerRefreshStillRejectsOriginalBusyOrNewLocalSelfWithoutDiscovery(bool busy)
    {
        var target = EndpointText.Parse("192.0.2.1:27184") with { Busy = busy };

        Assert.Equal(busy ? "ReceiverBusy" : "ChooseOtherDevice",
            ManualDestinationCheck.RejectionKey(target, [], endpoint => endpoint.Address.Equals(target.Address) &&
                endpoint.Port == target.Port));
    }

    private static ReceiverGroup Group(string id, params ReceiverCandidate[] candidates) =>
        new(id, "Receiver", false, null, candidates);

    private static ReceiverCandidate Candidate(string address, int index = 1) =>
        new(new(IPAddress.Parse(address), 27184, "Receiver", false),
            new($"network-{index}", index, $"Adapter {index}"), DateTimeOffset.UtcNow);

    [Fact]
    public void GuidCardsDistinguishEqualNamesAndPreferIpv4WithAutoChoice()
    {
        var rows = ReceiverRows.CreateGroups([
            Group("00000000000000000000000000000001", Candidate("2001:db8::1"), Candidate("192.0.2.1")),
            Group("00000000000000000000000000000002", Candidate("192.0.2.2"))], null, true);
        Assert.Equal(rows[0].Name, rows[1].Name);
        Assert.NotEqual(rows[0].CardKey, rows[1].CardKey);
        Assert.NotEqual(rows[0].IdentityLabel, rows[1].IdentityLabel);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), rows[0].Endpoint.Address);
        Assert.True(rows[0].ShowAddressSelector);
        Assert.False(rows[0].ShowAddressText);
        Assert.Null(rows[0].SelectedAddress!.Candidate);
        Assert.Equal("Address: Auto", rows[0].SelectedAddress!.Label);
        Assert.False(rows[1].ShowAddressSelector);
        Assert.True(rows[1].ShowAddressText);
    }

    [Fact]
    public void AddressChoiceLabelsAreLocalizedWithoutChangingSelectedEndpointOrConfirmedAddress()
    {
        var ipv4 = Candidate("192.0.2.1");
        var ipv6 = Candidate("2001:db8:1234:5678:9abc:def0:1234:5678");
        var group = Group("00000000000000000000000000000001", ipv4, ipv6);
        string Localize(string key) => key switch
        {
            "Auto" => "Automatisch",
            "AddressChoice" => "Adresse: {0}",
            _ => EnglishCatalog.Get(key)
        };
        var card = Assert.Single(ReceiverRows.CreateGroups([group], null, true, Localize));
        Assert.Equal("Adresse: Automatisch", card.SelectedAddress!.Label);
        Assert.Null(card.SelectedAddress.Candidate);
        card.SelectedAddress = card.AddressChoices.Single(choice => choice.Candidate == ipv6);
        Assert.Equal("Adresse: " + EndpointText.Format(ipv6.Endpoint.Address, ipv6.Endpoint.Port), card.SelectedAddress!.Label);
        Assert.Same(ipv6, card.SelectedAddress.Candidate);
        card.UpdateFrom(Assert.Single(ReceiverRows.CreateGroups([group], null, true, Localize)));
        Assert.Same(ipv6, card.SelectedAddress!.Candidate);
        var active = new OutgoingCast(ipv6.Endpoint with { InstanceId = group.InstanceId }, OutgoingPhase.Casting);
        card.UpdateFrom(Assert.Single(ReceiverRows.CreateGroups([group], active, false, Localize)));
        Assert.Equal(EndpointText.Format(ipv6.Endpoint.Address, ipv6.Endpoint.Port), card.DisplayAddress);
        Assert.False(card.ShowAddressSelector);
        Assert.True(card.CanAct);
    }

    [Fact]
    public void LinkLocalChoicesHideScopesDistinguishInterfacesAndRetainSelectionOnRefresh()
    {
        var first = Candidate("fe80::1%12", 12);
        var second = Candidate("fe80::1%13", 13);
        var unique = Candidate("fe80::2%14", 14);
        var group = Group("receiver", first, second, unique);
        var card = Assert.Single(ReceiverRows.CreateGroups([group], null, true));

        var firstChoice = card.AddressChoices.Single(choice => choice.Candidate == first);
        var secondChoice = card.AddressChoices.Single(choice => choice.Candidate == second);
        var uniqueChoice = card.AddressChoices.Single(choice => choice.Candidate == unique);
        Assert.Equal("Address: [fe80::1] : 27184 - Adapter 12 (12) - network-12", firstChoice.Label);
        Assert.Equal("Address: [fe80::1] : 27184 - Adapter 13 (13) - network-13", secondChoice.Label);
        Assert.Equal("Address: [fe80::2] : 27184", uniqueChoice.Label);
        card.SelectedAddress = secondChoice;

        card.UpdateFrom(Assert.Single(ReceiverRows.CreateGroups([group with
        {
            Endpoints = [first, second with { SeenAt = second.SeenAt.AddSeconds(1) }]
        }], null, true)));

        Assert.True(card.SelectedAddress!.Candidate!.Matches(second));
        Assert.Equal(IPAddress.Parse("fe80::1%13"), card.SelectedAddress.Candidate.Endpoint.Address);
        Assert.Same(second.Endpoint, card.SelectedAddress.Candidate.Endpoint);
        using var setup = new NearbyConnectionSetup(card.Group!, card.SelectedAddress.Candidate);
        Assert.Equal(IPAddress.Parse("fe80::1%13"), setup.InitialEndpoint.Address);
    }

    [Fact]
    public void LinkLocalChoicesWithDifferentPortsDoNotNeedInterfaceLabels()
    {
        var first = Candidate("fe80::1%12", 12);
        var second = Candidate("fe80::1%13", 13);
        second = second with { Endpoint = second.Endpoint with { Port = 27185 } };
        var card = Assert.Single(ReceiverRows.CreateGroups([Group("receiver", first, second)], null, true));

        Assert.Equal("Address: [fe80::1] : 27184",
            card.AddressChoices.Single(choice => choice.Candidate == first).Label);
        Assert.Equal("Address: [fe80::1] : 27185",
            card.AddressChoices.Single(choice => choice.Candidate == second).Label);
    }

    [Fact]
    public void NonLinkLocalChoiceLabelsKeepExistingScopeAndDuplicatePresentation()
    {
        var ipv4 = Candidate("192.0.2.1");
        var duplicateIpv4 = Candidate("192.0.2.1", 2);
        var global = Candidate("2001:db8::1%12", 12);
        var card = Assert.Single(ReceiverRows.CreateGroups(
            [Group("receiver", ipv4, duplicateIpv4, global)], null, true));

        Assert.Equal("Address: 192.0.2.1 : 27184 - Adapter 1 (1) - network-1",
            card.AddressChoices.Single(choice => choice.Candidate == ipv4).Label);
        Assert.Equal("Address: 192.0.2.1 : 27184 - Adapter 2 (2) - network-2",
            card.AddressChoices.Single(choice => choice.Candidate == duplicateIpv4).Label);
        Assert.Equal("Address: [2001:db8::1%12] : 27184",
            card.AddressChoices.Single(choice => choice.Candidate == global).Label);
    }

    [Fact]
    public void RefreshRetainsExactSelectionAndChoiceObjectsUntilCandidateExpires()
    {
        var first = Candidate("192.0.2.1");
        var second = Candidate("192.0.2.1", 2);
        var group = Group("00000000000000000000000000000001", first, second);
        var card = Assert.Single(ReceiverRows.CreateGroups([group], null, true));
        card.SelectedAddress = card.AddressChoices[2];
        var choices = card.AddressChoices;
        var captured = card.SelectedAddress.Candidate;
        Assert.NotEqual(choices[1].Label, choices[2].Label);
        card.UpdateFrom(Assert.Single(ReceiverRows.CreateGroups([group with
        {
            Endpoints = [first with { SeenAt = first.SeenAt.AddSeconds(1) }, second with { SeenAt = second.SeenAt.AddSeconds(1) }]
        }], null, true)));
        Assert.Same(choices, card.AddressChoices);
        Assert.Same(captured, card.SelectedAddress!.Candidate);
        Assert.True(card.SelectedAddress.Candidate!.Matches(second));
        card.UpdateFrom(Assert.Single(ReceiverRows.CreateGroups([group with { Endpoints = [first] }], null, true)));
        Assert.Null(card.SelectedAddress!.Candidate);
        Assert.True(captured!.Matches(second));
    }

    [Theory]
    [InlineData(OutgoingPhase.Connecting)]
    [InlineData(OutgoingPhase.Casting)]
    public void ActiveGuidCardKeepsConfirmedAddressAndStopWhenDiscoveryChangesOrExpires(OutgoingPhase phase)
    {
        var candidate = Candidate("192.0.2.1");
        var id = "00000000000000000000000000000001";
        var group = Group(id, candidate, Candidate("2001:db8::1"));
        var card = Assert.Single(ReceiverRows.CreateGroups([group], null, true));
        var target = candidate.Endpoint with { InstanceId = id };
        var active = new OutgoingCast(target, phase);
        card.UpdateFrom(Assert.Single(ReceiverRows.CreateGroups([group with { Busy = true }], active, false)));
        Assert.True(card.IsActive);
        Assert.True(card.CanAct);
        Assert.False(card.ShowAddressSelector);
        Assert.False(card.CanSelectAddress);
        Assert.True(card.ShowAddressText);
        Assert.Equal(target, card.Endpoint);
        card.UpdateFrom(Assert.Single(ReceiverRows.CreateGroups([], active, false)));
        Assert.Equal(id, card.CardKey);
        Assert.Equal(target, card.Endpoint);
        Assert.True(card.CanAct);
    }

    [Theory]
    [InlineData(OutgoingPhase.Connecting, "Cancel", true)]
    [InlineData(OutgoingPhase.Casting, "Stop", true)]
    [InlineData(OutgoingPhase.Stopping, "Stop", false)]
    public void ManualActiveAddressIsNotRepeatedWithoutAcquiringDiscoveryIdentity(
        OutgoingPhase phase, string action, bool canAct)
    {
        var target = EndpointText.Parse("192.0.2.1 : 27184");
        var active = new OutgoingCast(target, phase, "Audio only", "Encoder", "Notice");
        var row = Assert.Single(ReceiverRows.CreateGroups(
            [Group("nearby", Candidate("192.0.2.1"), Candidate("192.0.2.1", 2))], active, false));

        Assert.Same(target, row.Endpoint);
        Assert.Equal(target.Key, row.CardKey);
        Assert.Null(row.Group);
        Assert.Null(row.Endpoint.InstanceId);
        Assert.Empty(row.IdentityLabel);
        Assert.Empty(row.AddressChoices);
        Assert.True(row.IsActive);
        Assert.Equal(action, row.ActionLabel);
        Assert.Equal(canAct, row.CanAct);
        Assert.Equal(active.Parameters, row.Parameters);
        Assert.Equal(active.Encoder, row.Encoder);
        Assert.Equal(active.Notice, row.Notice);
    }

    [Theory]
    [InlineData("[2001:0db8:0:0:0:0:0:1]:27184", "2001:db8::1", 27184, true)]
    [InlineData("[fe80::1%3]:27184", "fe80::1%3", 27184, true)]
    [InlineData("[fe80::1%3]:27184", "fe80::1%4", 27184, false)]
    [InlineData("[fe80::1]:27184", "fe80::1%3", 27184, false)]
    [InlineData("192.0.2.1:27184", "192.0.2.1", 27185, false)]
    [InlineData("192.0.2.1:27184", "192.0.2.2", 27184, false)]
    [InlineData("192.0.2.1:27184", "::ffff:192.0.2.1", 27184, false)]
    public void ManualOverlapUsesParsedAddressIncludingScopeAndExactPort(
        string manual, string discovered, int port, bool overlaps)
    {
        var candidate = Candidate(discovered);
        candidate = candidate with { Endpoint = candidate.Endpoint with { Port = port } };
        var active = new OutgoingCast(EndpointText.Parse(manual));

        var rows = ReceiverRows.CreateGroups([Group("nearby", candidate)], active, false);

        Assert.Equal(overlaps ? 1 : 2, rows.Length);
        Assert.Same(active.Target, rows[0].Endpoint);
        Assert.Null(rows[0].Group);
        if (!overlaps)
        {
            Assert.Equal("nearby", rows[1].CardKey);
            Assert.False(rows[1].CanAct);
        }
    }

    [Fact]
    public void ManualOverlapKeepsOtherGroupEndpointsAndNearbyOrderWithoutChangingDiscovery()
    {
        var matching = Candidate("192.0.2.1");
        var alternative = Candidate("2001:db8::1");
        var group = Group("nearby", matching, alternative);
        var active = new OutgoingCast(matching.Endpoint);

        var rows = ReceiverRows.CreateGroups(
            [Group("first", Candidate("192.0.2.2")), group, Group("last", Candidate("192.0.2.3"))], active, false);

        Assert.Equal(new[] { active.Target.Key, "first", "nearby", "last" }, rows.Select(row => row.CardKey));
        Assert.Same(alternative, Assert.Single(rows[2].Group!.Endpoints));
        Assert.Equal(alternative.Endpoint.Address, rows[2].Endpoint.Address);
        Assert.False(rows[2].CanAct);
        Assert.Equal(2, group.Endpoints.Count);
        Assert.Equal(2, Assert.Single(ReceiverRows.CreateGroups([group], null, true)).Group!.Endpoints.Count);
    }

    [Fact]
    public void ConflictingInstanceClaimsRemainVisibleForManualAndIdentifiedCasts()
    {
        var candidate = Candidate("192.0.2.1");
        var groups = new[] { Group("first", candidate), Group("second", candidate) };
        var manual = new OutgoingCast(candidate.Endpoint);

        var manualRows = ReceiverRows.CreateGroups(groups, manual, false);

        Assert.Equal(new[] { manual.Target.Key, "first", "second" }, manualRows.Select(row => row.CardKey));
        Assert.All(manualRows.Skip(1), row => Assert.Single(row.Group!.Endpoints));
        Assert.Null(manualRows[0].Group);

        var identified = manual with { Target = candidate.Endpoint with { InstanceId = "first" } };
        var identifiedRows = ReceiverRows.CreateGroups(groups, identified, false);
        Assert.Equal(new[] { "first", "second" }, identifiedRows.Select(row => row.CardKey));
        Assert.Equal("first", identifiedRows[0].Group!.InstanceId);
        Assert.Single(identifiedRows[1].Group!.Endpoints);

        var absentIdentity = manual with { Target = candidate.Endpoint with { InstanceId = "absent" } };
        var absentRows = ReceiverRows.CreateGroups([groups[0]], absentIdentity, false);
        Assert.Equal(new[] { "absent", "first" }, absentRows.Select(row => row.CardKey));
        Assert.Null(absentRows[0].Group);
    }

    private static ReceiverEndpoint Device(int last, bool busy = false) =>
        new(IPAddress.Parse($"192.0.2.{last}"), 27184, "Receiver", busy);

    [Fact]
    public void IdleRowsKeepAvailableAndBusySemantics()
    {
        var rows = ReceiverRows.Create([Device(1), Device(2, true)], null, true);
        Assert.Equal("Available", rows[0].Status);
        Assert.True(rows[0].CanAct);
        Assert.Equal("Busy", rows[1].Status);
        Assert.False(rows[1].CanAct);
        Assert.All(rows, row => Assert.Equal("Send", row.ActionLabel));
    }

    [Theory]
    [InlineData(OutgoingPhase.Connecting, "Connecting...", "Cancel", true)]
    [InlineData(OutgoingPhase.Casting, "Casting", "Stop", true)]
    [InlineData(OutgoingPhase.Stopping, "Stopping...", "Stop", false)]
    public void ActiveDestinationOwnsItsStatusActionAndParameters(OutgoingPhase phase, string status, string action, bool enabled)
    {
        var active = new OutgoingCast(Device(2), phase, "AV1 - 1920 x 1200", "Hardware encoder");
        var rows = ReceiverRows.Create([Device(1, true), Device(2, true)], active, false);
        Assert.Equal(active.Target, rows[0].Endpoint);
        Assert.True(rows[0].IsActive);
        Assert.Equal(status, rows[0].Status);
        Assert.Equal(action, rows[0].ActionLabel);
        Assert.Equal(enabled, rows[0].CanAct);
        Assert.Equal(active.Parameters, rows[0].Parameters);
        Assert.Equal(active.Encoder, rows[0].Encoder);
        Assert.Equal("Busy", rows[1].Status);
        Assert.False(rows[1].CanAct);
    }

    [Fact]
    public void DiscoveryExpiryAndManualEntryCannotRemoveTheActiveControl()
    {
        var active = new OutgoingCast(Device(2), OutgoingPhase.Casting);
        var first = ReceiverRows.Create([Device(1), Device(2, true)], active, false);
        var expired = ReceiverRows.Create([Device(1)], active, false);
        Assert.Equal(first[0], expired[0]);
        var manual = Assert.Single(ReceiverRows.Create([], active, false));
        Assert.Equal("Stop", manual.ActionLabel);
        Assert.True(manual.CanAct);
        Assert.Empty(ReceiverRows.Create([], null, true));
    }

    [Fact]
    public void SameNameDoesNotConfuseDifferentTargetsAndActiveAdvertisementsAreNotDuplicated()
    {
        var active = new OutgoingCast(Device(2), OutgoingPhase.Casting);
        var rows = ReceiverRows.Create([Device(1, true), Device(2, true), Device(2, true)], active, false);
        Assert.Equal(2, rows.Length);
        Assert.Single(rows, row => row.IsActive);
        Assert.Equal(Device(1, true), rows[1].Endpoint);
        Assert.Equal("Busy", rows[1].Status);
    }

    [Fact]
    public void StopIsTerminalUntilCleanupEvenIfLateStreamingStatusArrives()
    {
        var active = new OutgoingCast(Device(2)).ApplyStatus("Negotiating").ApplyStatus("Streaming");
        Assert.Equal(OutgoingPhase.Casting, active.Phase);
        var stopping = active.ApplyStatus("Stopping");
        Assert.Equal(stopping, stopping.ApplyStatus("Streaming"));
        Assert.Equal(stopping, stopping.ApplyStatus("Receiver warning: late callback"));
    }

    [Fact]
    public void WarningsRemainVisibleWithoutChangingCastingToBusy()
    {
        var active = new OutgoingCast(Device(2), OutgoingPhase.Casting).ApplyStatus("Receiver warning: decoder notice");
        var row = Assert.Single(ReceiverRows.Create([], active, false));
        Assert.Equal("Casting", row.Status);
        Assert.Equal(active.Notice, row.Notice);
        Assert.Equal("Stop", row.ActionLabel);
    }
}
