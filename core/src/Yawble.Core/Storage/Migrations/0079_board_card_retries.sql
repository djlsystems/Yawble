-- 0079 the retry deliverables of a card: a host the person allowed after the member who asked had nothing open any
-- more starts one new deliverable for the team's Manager, marked in its first instruction's payload as the retry of the
-- blocked card(s) (retryOfCards, Integrations/NetworkAsks.cs). The board makes no card for it and records it here, one
-- row per (card, deliverable), so the card lists it (board.card / board.list "retries", the board tool's show).
-- Deleted with its card: ON DELETE CASCADE, and BoardStore.DeleteTeam deletes a team's rows with its cards.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

CREATE TABLE board_card_retries (
    card_id     INTEGER NOT NULL REFERENCES board_cards(id) ON DELETE CASCADE,
    deliverable INTEGER NOT NULL,
    at          TEXT    NOT NULL,
    PRIMARY KEY (card_id, deliverable)
);
