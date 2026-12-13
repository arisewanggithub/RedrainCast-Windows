using System.Collections.ObjectModel;
using System.Net;
using RedrainCast.App;
using RedrainCast.Core;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Tests;

public sealed class ReceiverCardOrderingTests
{
    private static ReceiverCandidate Candidate(string address) =>
        new(new(IPAddress.Parse(address), 27184, "Receiver", false),
            new("test-network", 1, "Test adapter"), DateTimeOffset.UnixEpoch);

    private static ReceiverGroup Group(string id, string name, params string[] addresses) =>
        new(id, name, false, null, addresses.Select(Candidate).ToArray());

    private static ReceiverRow[] Rows(ReceiverGroup[] groups, OutgoingCast? active) =>
        ReceiverRows.CreateGroups(groups, active, true, actionHelp: (action, name) => $"{action}: {name}");

    [Fact]
    public void OpenAddressPopupKeepsRefreshesStableButRecognizesDiscoveryChanges()
    {
        var first = Group("first", "First", "192.0.2.1", "2001:db8::1");
        var second = Group("second", "Second", "192.0.2.2");
        var cards = new ObservableCollection<ReceiverRow>();
        ReceiverCardReconciliation.Update(cards, Rows([first, second], null));
        var firstCard = cards[0];
        firstCard.SelectedAddress = firstCard.AddressChoices[2];
        var selection = firstCard.SelectedAddress;
        var choices = firstCard.AddressChoices;
        var refreshed = first with
        {
            Endpoints = first.Endpoints.Select(candidate => candidate with { SeenAt = candidate.SeenAt.AddSeconds(1) }).ToArray()
        };

        Assert.True(ReceiverCardReconciliation.IsCurrent(cards, Rows([refreshed, second], null)));
        Assert.Same(selection, firstCard.SelectedAddress);
        Assert.Same(choices, firstCard.AddressChoices);
        Assert.False(ReceiverCardReconciliation.IsCurrent(cards, Rows([first with { Busy = true }, second], null)));
        Assert.False(ReceiverCardReconciliation.IsCurrent(cards, Rows([first with { Endpoints = [first.Endpoints[0]] }, second], null)));
        Assert.False(ReceiverCardReconciliation.IsCurrent(cards, Rows([first], null)));
        Assert.False(ReceiverCardReconciliation.IsCurrent(cards, Rows([second, first], null)));

        ReceiverCardReconciliation.Update(cards, Rows([first with { Busy = true }], null));
        Assert.Same(firstCard, Assert.Single(cards));
        Assert.Equal("Busy", firstCard.Status);
        Assert.False(firstCard.CanAct);
    }

    [Fact]
    public void ActivatingExistingSecondCardMovesItFirstWithoutLosingSelectionOrAction()
    {
        var first = Group("first", "First", "192.0.2.1");
        var second = Group("second", "Second", "192.0.2.2", "2001:db8::2");
        var cards = new ObservableCollection<ReceiverRow>();
        ReceiverCardReconciliation.Update(cards, Rows([first, second], null));
        var firstCard = cards[0];
        var secondCard = cards[1];
        secondCard.SelectedAddress = secondCard.AddressChoices[2];
        var selection = secondCard.SelectedAddress;
        var choices = secondCard.AddressChoices;
        var active = new OutgoingCast(second.Endpoints[1].Endpoint with { InstanceId = second.InstanceId, Name = second.Name });

        ReceiverCardReconciliation.Update(cards, Rows([first, second], active));

        Assert.Equal(2, cards.Count);
        Assert.Same(secondCard, cards[0]);
        Assert.Same(firstCard, cards[1]);
        Assert.Same(selection, secondCard.SelectedAddress);
        Assert.Same(choices, secondCard.AddressChoices);
        Assert.True(secondCard.IsActive);
        Assert.True(secondCard.CanAct);
        Assert.Equal("Cancel: Second", secondCard.ActionHelp);

        var collectionChanges = 0;
        cards.CollectionChanged += (_, _) => collectionChanges++;
        ReceiverCardReconciliation.Update(cards, Rows([first, second], active));
        Assert.Equal(0, collectionChanges);
    }

    [Fact]
    public void DiscoveryChangesAndManualCastMaintainOrderAndExistingCardState()
    {
        var first = Group("first", "First", "192.0.2.1");
        var second = Group("second", "Second", "192.0.2.2", "2001:db8::2");
        var third = Group("third", "Third", "192.0.2.3");
        var cards = new ObservableCollection<ReceiverRow>();
        ReceiverCardReconciliation.Update(cards, Rows([first, second], null));
        var secondCard = cards[1];
        secondCard.SelectedAddress = secondCard.AddressChoices[2];
        var selection = secondCard.SelectedAddress;
        var choices = secondCard.AddressChoices;
        var active = new OutgoingCast(second.Endpoints[0].Endpoint with { InstanceId = second.InstanceId });

        ReceiverCardReconciliation.Update(cards, Rows([second, third], active));
        Assert.Equal(2, cards.Count);
        Assert.Same(secondCard, cards[0]);
        Assert.Equal(third.InstanceId, cards[1].CardKey);

        var manual = new OutgoingCast(new(IPAddress.Parse("192.0.2.4"), 27184, "Manual", false));
        ReceiverCardReconciliation.Update(cards, Rows([first, second], manual));
        Assert.Equal(3, cards.Count);
        Assert.True(cards[0].IsActive);
        Assert.Equal("Manual", cards[0].Name);
        Assert.Equal(first.InstanceId, cards[1].CardKey);
        Assert.Same(secondCard, cards[2]);
        Assert.Same(selection, secondCard.SelectedAddress);

        ReceiverCardReconciliation.Update(cards, Rows([second, first], null));
        Assert.Equal(2, cards.Count);
        Assert.Same(secondCard, cards[0]);
        Assert.Equal(first.InstanceId, cards[1].CardKey);
        Assert.False(secondCard.IsActive);
        Assert.Equal("Send: Second", secondCard.ActionHelp);
        Assert.Same(selection, secondCard.SelectedAddress);
        Assert.Same(choices, secondCard.AddressChoices);
    }

    [Fact]
    public void ManualOverlapRefreshKeepsActiveCardAndOtherCardsSelectionsWhileDiscoveryChanges()
    {
        var overlapping = Group("overlapping", "Nearby", "192.0.2.1", "2001:db8::1");
        var other = Group("other", "Other", "192.0.2.2", "2001:db8::2");
        var manual = new OutgoingCast(EndpointText.Parse("192.0.2.1:27184"));
        var cards = new ObservableCollection<ReceiverRow>();
        ReceiverCardReconciliation.Update(cards, Rows([other], manual));
        var activeCard = cards[0];
        var otherCard = cards[1];
        otherCard.SelectedAddress = otherCard.AddressChoices[2];
        var selection = otherCard.SelectedAddress;
        var choices = otherCard.AddressChoices;

        ReceiverCardReconciliation.Update(cards, Rows([overlapping, other], manual));

        Assert.Equal(new[] { manual.Target.Key, "overlapping", "other" }, cards.Select(card => card.CardKey));
        Assert.Same(activeCard, cards[0]);
        Assert.Same(manual.Target, activeCard.Endpoint);
        Assert.Null(activeCard.Group);
        Assert.Empty(activeCard.IdentityLabel);
        Assert.Equal("Cancel: Manual receiver", activeCard.ActionHelp);
        Assert.Same(otherCard, cards[2]);
        Assert.Same(selection, otherCard.SelectedAddress);
        Assert.Same(choices, otherCard.AddressChoices);
        Assert.Equal(IPAddress.Parse("2001:db8::1"), Assert.Single(cards[1].Group!.Endpoints).Endpoint.Address);

        ReceiverCardReconciliation.Update(cards, Rows([overlapping with
        {
            Endpoints = [overlapping.Endpoints[0]]
        }, other], manual with { Phase = OutgoingPhase.Casting }));

        Assert.Equal(2, cards.Count);
        Assert.Same(activeCard, cards[0]);
        Assert.Equal("Stop: Manual receiver", activeCard.ActionHelp);
        Assert.True(activeCard.CanAct);
        Assert.Same(otherCard, cards[1]);
        Assert.Same(selection, otherCard.SelectedAddress);

        ReceiverCardReconciliation.Update(cards, Rows([overlapping, other], null));

        Assert.Equal(new[] { "overlapping", "other" }, cards.Select(card => card.CardKey));
        Assert.DoesNotContain(activeCard, cards);
        Assert.Equal(2, cards[0].Group!.Endpoints.Count);
        Assert.Same(otherCard, cards[1]);
        Assert.Same(selection, otherCard.SelectedAddress);
        Assert.Same(choices, otherCard.AddressChoices);
    }
}
