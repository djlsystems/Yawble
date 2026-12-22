-- 0120 a setup note for a Connection and for each sort of integration: a line the person writes about how to set it up
-- ("Get the key under Account > API"). It is written into a team file next to the description, so the person who imports the team
-- sees it. At most 500 characters (the RPC checks); '' is no note.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE connections        ADD COLUMN setup_note TEXT NOT NULL DEFAULT '';
ALTER TABLE integrations       ADD COLUMN setup_note TEXT NOT NULL DEFAULT '';
ALTER TABLE mcp_servers        ADD COLUMN setup_note TEXT NOT NULL DEFAULT '';
ALTER TABLE apis               ADD COLUMN setup_note TEXT NOT NULL DEFAULT '';
ALTER TABLE email_integrations ADD COLUMN setup_note TEXT NOT NULL DEFAULT '';
