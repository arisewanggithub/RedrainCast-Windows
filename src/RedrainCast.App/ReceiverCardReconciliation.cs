using System.Collections.ObjectModel;
using RedrainCast.Core;

namespace RedrainCast.App;

internal static class ReceiverCardReconciliation
{
    internal static bool IsCurrent(ObservableCollection<ReceiverRow> cards, ReceiverRow[] rows) =>
        cards.Count == rows.Length && cards.Zip(rows).All(pair =>
            pair.First.CardKey == pair.Second.CardKey &&
            pair.First.Endpoint == pair.Second.Endpoint &&
            pair.First.IsActive == pair.Second.IsActive &&
            pair.First.CanAct == pair.Second.CanAct &&
            pair.First.Status == pair.Second.Status &&
            pair.First.ActionLabel == pair.Second.ActionLabel &&
            pair.First.Parameters == pair.Second.Parameters &&
            pair.First.Encoder == pair.Second.Encoder &&
            pair.First.Notice == pair.Second.Notice &&
            pair.First.AccessibleAction == pair.Second.AccessibleAction &&
            pair.First.IdentityLabel == pair.Second.IdentityLabel &&
            pair.First.AddressChoices.Select(choice => (choice.Label, choice.Candidate?.Endpoint, choice.Candidate?.Context))
                .SequenceEqual(pair.Second.AddressChoices.Select(choice =>
                    (choice.Label, choice.Candidate?.Endpoint, choice.Candidate?.Context))));

    internal static void Update(ObservableCollection<ReceiverRow> cards, ReceiverRow[] rows)
    {
        for (var index = cards.Count - 1; index >= 0; index--)
            if (!rows.Any(row => row.CardKey == cards[index].CardKey)) cards.RemoveAt(index);
        for (var index = 0; index < rows.Length; index++)
        {
            var existingIndex = index;
            while (existingIndex < cards.Count && cards[existingIndex].CardKey != rows[index].CardKey) existingIndex++;
            if (existingIndex == cards.Count) cards.Insert(index, rows[index]);
            else
            {
                if (existingIndex != index) cards.Move(existingIndex, index);
                cards[index].UpdateFrom(rows[index]);
            }
        }
    }
}
