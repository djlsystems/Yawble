-- 0118 host runs: a covered request that got its covering run's result is recorded as reused from that run.
-- An ended row (a result is set) still covered by another run and not yet marked reused gets what HostTaskStore.MarkAttached
-- writes now: reused = 1, reused_from the covering run, duration_ms 0, and the covering run's input_hash and tested_commit.
-- A covered request that ran on its own had its cover cleared, and a cancelled one has no result: neither changes.
-- Running it again changes nothing (only rows with reused = 0 are touched).
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
UPDATE host_task_runs
SET reused = 1,
    reused_from = covered_by_run_id,
    duration_ms = 0,
    input_hash = (SELECT c.input_hash FROM host_task_runs c WHERE c.id = host_task_runs.covered_by_run_id),
    tested_commit = (SELECT c.tested_commit FROM host_task_runs c WHERE c.id = host_task_runs.covered_by_run_id)
WHERE covered_by_run_id IS NOT NULL
  AND reused = 0
  AND result IS NOT NULL
  AND EXISTS (SELECT 1 FROM host_task_runs c WHERE c.id = host_task_runs.covered_by_run_id);
