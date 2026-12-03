-- 0080 one Needs you entry for a card's or run's hosts (Integrations/NetworkAsks.cs).
-- network_asks gains ask_group: what the ask came from, so one member's waiting asks from the same card ("c:<card id>")
-- or, with no card known, the same deliverable ("d:<deliverable>") are one item in Needs you, answered together. NULL: a
-- gateway refusal with no run going (the ask is an item alone, or groups by registrable domain as before). Kept and
-- deleted with its row (the Approvals log's prune, Logs/LogSources.cs; a deleted team's rows).
-- board_card_hosts: the hosts the Manager named on a card (board plan/edit hosts); those not already allowed are asked in
-- one entry when a member is told the card. Deleted with its card: ON DELETE CASCADE, and BoardStore.DeleteTeam deletes a
-- team's rows with its cards; board edit with hosts replaces the card's list.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

ALTER TABLE network_asks ADD COLUMN ask_group TEXT;

CREATE TABLE board_card_hosts (
    card_id  INTEGER NOT NULL REFERENCES board_cards(id) ON DELETE CASCADE,
    host     TEXT    NOT NULL,
    position INTEGER NOT NULL,
    PRIMARY KEY (card_id, host)
);
