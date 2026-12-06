-- 0087 host programs take checked parameters.
-- host_tasks.params: the task's parameters as JSON [{name, kind, min, max, choices}]; '[]' for a task without any (every
-- task saved before this step). Each parameter's place is an argument that is exactly "{name}".
-- host_task_runs.param_values: the values a run passed to its program as JSON {name: value} (a commit as its full sha);
-- NULL for a run of a task without parameters.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE host_tasks ADD COLUMN params TEXT NOT NULL DEFAULT '[]';
ALTER TABLE host_task_runs ADD COLUMN param_values TEXT NULL;
