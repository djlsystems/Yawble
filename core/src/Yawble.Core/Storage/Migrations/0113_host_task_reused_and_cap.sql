-- 0113 host programs: a request answered by reuse leaves its own row, and a program may cap its executed runs per deliverable.
-- host_task_runs.reused: 1 for a row written for a request that was answered with an earlier pass (nothing ran); reused_from: the run it reused.
-- host_tasks.max_runs_per_deliverable: NULL (no cap) or the most executed runs of the program one deliverable gets before the person is asked.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE host_task_runs ADD COLUMN reused INTEGER NOT NULL DEFAULT 0;
ALTER TABLE host_task_runs ADD COLUMN reused_from INTEGER NULL;
ALTER TABLE host_tasks ADD COLUMN max_runs_per_deliverable INTEGER NULL;
