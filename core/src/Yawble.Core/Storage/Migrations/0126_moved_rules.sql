-- 0126 the CLI rules a team move wrote to hold the team back: 1 on an ask or deny row the move wrote for the moved team, NULL on every other
-- row. A commit rule for all teams ("Always allow, any commit") does not loosen a call such a row matches. The mark goes when the person
-- changes the rule: every writer replaces the row, and only a row saved again with the same decision keeps it.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE integration_rules ADD COLUMN moved INTEGER NULL CHECK (moved IS NULL OR moved = 1);
