-- 0115 host programs moved with their team.
-- host_task_approvals.carried_json: NULL, or the pin of an approval carried from another computer (the command, the
-- program's binary and the pinned files as approved there). It covers a run here only once what would run here matches it;
-- otherwise the person is asked again, with the reason.
-- host_task_needs: what a program needs on this computer (the program and its toolchains, as JSON); waiting is NULL or
-- what is still missing ("waiting: ..."), set and cleared each time the program is asked to run.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE host_task_approvals ADD COLUMN carried_json TEXT NULL;

CREATE TABLE host_task_needs (
    task_id    INTEGER PRIMARY KEY REFERENCES host_tasks(id) ON DELETE CASCADE,
    needs_json TEXT NOT NULL,
    waiting    TEXT NULL,
    checked_at TEXT NULL
) STRICT;
