-- 0121 a "Ready on this computer" item of kind 'notLinked' can carry the entry of the team file it is about (subject 'link'): the
-- Connection or integration the file described, as the file wrote it (JSON), so the item can be matched again against what this
-- computer has when the checklist is read. Empty for every other item.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE team_ready_items ADD COLUMN link_entry TEXT NOT NULL DEFAULT '';
