namespace Yawble.Core.Board;

/// <summary>What the list of a deliverable's needs reads of the board. Reads only.</summary>
public sealed partial class BoardService
{
    public CardRow? Card(long id) => store.Card(id);

    /// <summary>The label (B007) of the backlog item a deliverable was dispatched for; null when none was.</summary>
    public string? ItemLabelOfDeliverable(long deliverable) => store.ItemDispatchedAs(deliverable)?.Label;
}
