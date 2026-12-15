namespace Yawble.Core.Board;

public sealed partial class BoardStore
{
    /// <summary>Every card of a backlog item, whichever deliverable it was done under (the card's item is B7, b7 or 7 for item 7).</summary>
    public IReadOnlyList<CardRow> CardsOfItem(long itemId) =>
        [.. Query($"SELECT {CardColumns} FROM board_cards WHERE item IS NOT NULL;", ReadCard).Where(c => ItemId(c.Item) == itemId)];
}
