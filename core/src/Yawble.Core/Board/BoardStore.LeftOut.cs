namespace Yawble.Core.Board;

public sealed partial class BoardStore
{
    /// <summary>
    /// The cards raised in Needs you as left out of Done (<see cref="LeftOutCards"/>) that still are: out of Done, not
    /// cleared, still ended by their deliverable's completion; each with the time of its newest raise line.
    /// </summary>
    public IReadOnlyList<(CardRow Card, string RaisedAt)> RaisedLeftOutCards() =>
        Query(
            $"""
            SELECT {CardColumns}, raised FROM (
                SELECT *, (SELECT max(t.at) FROM board_trail t WHERE t.card_id = board_cards.id AND t.kind = $k AND t.source = $s) AS raised
                FROM board_cards WHERE ended_how = 'completed' AND lane <> 'done' AND cleared_at IS NULL)
            WHERE raised IS NOT NULL ORDER BY raised, id;
            """,
            r => (ReadCard(r), r.GetString(18)), ("$k", LeftOutCards.TrailKind), ("$s", BoardProjector.BoardSource));
}
