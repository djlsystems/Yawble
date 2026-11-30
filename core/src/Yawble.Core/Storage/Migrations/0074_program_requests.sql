-- 0074 programs agents may run: a host task is one entry of a team's list of programs the person allowed. An entry
-- comes from the person (set up by hand) or from a request the Concierge or the team's Manager made.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

-- Where it runs when that is a folder of the team outside every repository (a full path); NULL: a folder of a repository.
ALTER TABLE host_tasks ADD COLUMN folder TEXT NULL;
-- 'person': set up by hand in Settings. 'request': made by a request (asked_by: who asked, reason: their sentence).
ALTER TABLE host_tasks ADD COLUMN origin TEXT NOT NULL DEFAULT 'person' CHECK (origin IN ('person', 'request'));
ALTER TABLE host_tasks ADD COLUMN asked_by TEXT NULL;
ALTER TABLE host_tasks ADD COLUMN reason TEXT NULL;
-- 0 while a request's entry waits for the person's first answer: nothing is allowed yet. 1 once the person allowed it
-- (once or always) or set it up.
ALTER TABLE host_tasks ADD COLUMN allowed INTEGER NOT NULL DEFAULT 1;
-- 1 when the person set the entry up, or allowed it, on this computer (not over the Cloud Link).
ALTER TABLE host_tasks ADD COLUMN confirmed INTEGER NOT NULL DEFAULT 1;
