-- 0091 host runs that join a duplicate or fold into a run of a newer commit, and how many runs of a task start at once.
-- host_tasks.runs_at_once: up to how many runs of the task run together (1: one at a time, as before).
-- host_task_runs.covered_by_run_id / covered_relation / covered_commit / covering_commit: a request that waits on another
--   run instead of running itself ('same': the same task and values; 'ancestor': its commit is an ancestor of that run's).
--   The commits are full shas; both null for 'same' on a task without a commit parameter. All null for any other run.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE host_tasks ADD COLUMN runs_at_once INTEGER NOT NULL DEFAULT 1 CHECK (runs_at_once BETWEEN 1 AND 8);
ALTER TABLE host_task_runs ADD COLUMN covered_by_run_id INTEGER NULL;
ALTER TABLE host_task_runs ADD COLUMN covered_relation TEXT NULL CHECK (covered_relation IS NULL OR covered_relation IN ('same', 'ancestor'));
ALTER TABLE host_task_runs ADD COLUMN covered_commit TEXT NULL;
ALTER TABLE host_task_runs ADD COLUMN covering_commit TEXT NULL;
-- host_task_runs.cover_note: for a request that was covered and then runs on its own after all, why ("run 12 failed, so
--   1a2b3c4 runs on its own as run 10"). Null for any other run.
ALTER TABLE host_task_runs ADD COLUMN cover_note TEXT NULL;
