-- 0095 the board view reads its cards by lane and cleared state, newest first, from an index: the uncleared cards
-- not in Done, the newest uncleared Done cards (capped), the counts of uncleared Done and of cleared cards, and pages
-- of cleared cards by cleared time. team rides along so a team filter is answered from the index too, without
-- reading the rows (and their bodies) of cards that are not shown.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
CREATE INDEX ix_board_cards_lane_cleared ON board_cards(lane, cleared_at, updated_at, team);
