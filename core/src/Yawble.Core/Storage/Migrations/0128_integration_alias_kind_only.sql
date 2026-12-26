-- 0128 an alias that counts only for a name written with its kind: 1 on a mailbox's row means "email:Twilio" is that mailbox and plain
-- "Twilio" is read as if the row were not there. A team can have an API that its scripts call "Twilio" and a mailbox whose own name is
-- "Twilio"; when a move renames the mailbox, an ordinary row would take the plain name away from the API, since a mailbox's alias is read first.
-- Every row that exists when this step runs counts for both ways of writing the name, as before (0).
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE integration_aliases ADD COLUMN kind_only INTEGER NOT NULL DEFAULT 0 CHECK (kind_only IN (0, 1));
