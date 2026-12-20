-- 0111 host programs: the files a program's result depends on, and a record of what each run that ended found.
-- host_tasks.inputs: JSON list of repository globs ('!' leads an exclusion); '[]' (the whole tree) by default, so every task saved before keeps its meaning.
-- host_task_runs gains the record: input_hash (what the result depends on, null when the run had no repository tree) and
--   tested_commit (the commit whose tree was hashed: a commit parameter's value, else the commit the run started on), result
--   ('passed', 'failed' or 'stopped'; null for a run that never ran), duration_ms, and the counts and failing test names a results
--   file fills in later (null until then).
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE host_tasks ADD COLUMN inputs TEXT NOT NULL DEFAULT '[]';
ALTER TABLE host_task_runs ADD COLUMN input_hash TEXT NULL;
ALTER TABLE host_task_runs ADD COLUMN tested_commit TEXT NULL;
ALTER TABLE host_task_runs ADD COLUMN result TEXT NULL CHECK (result IS NULL OR result IN ('passed', 'failed', 'stopped'));
ALTER TABLE host_task_runs ADD COLUMN duration_ms INTEGER NULL;
ALTER TABLE host_task_runs ADD COLUMN tests_passed INTEGER NULL;
ALTER TABLE host_task_runs ADD COLUMN tests_failed INTEGER NULL;
ALTER TABLE host_task_runs ADD COLUMN failing_tests TEXT NULL;
CREATE INDEX ix_host_task_runs_reuse ON host_task_runs(team_id, task_name, input_hash) WHERE result = 'passed';
