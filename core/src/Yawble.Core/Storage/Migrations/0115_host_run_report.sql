-- 0115 host runs: the report a run leaves.
-- host_task_runs.tests_skipped: NULL or how many tests the run skipped (from its results file or its own result line).
-- host_task_runs.report_json: NULL or the events the program printed (steps, progress, summary, result, failures) and the results file as read, so the report of an ended run survives a restart.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE host_task_runs ADD COLUMN tests_skipped INTEGER NULL;
ALTER TABLE host_task_runs ADD COLUMN report_json TEXT NULL;
