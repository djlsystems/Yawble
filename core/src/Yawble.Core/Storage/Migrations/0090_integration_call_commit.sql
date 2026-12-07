-- 0090 the commit a call ran with, when an "Always allow, any commit" rule allowed it.
-- integration_calls.commit_sha: the full sha the line's <commit> word resolved to in the team's repository (null for every
--   other call).
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE integration_calls ADD COLUMN commit_sha TEXT NULL;
