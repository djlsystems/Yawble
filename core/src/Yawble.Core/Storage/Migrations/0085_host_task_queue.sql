-- 0085 an approved host task run waits its turn instead of being refused while its task or its checkout is busy.
-- host_task_runs.state gains 'queued' (allowed, waiting for the run ahead to end; started_at is when it was queued until
-- it starts) and 'not-run' (it left the queue without running: cancelled, or the app restarted first).
-- waits_for_run_id: the run it waits for (NULL once it starts or leaves the queue). not_run_reason: why it never ran, or
-- why a queued run was refused when its turn came. deliverable and causation_seq: where its asker is woken when it
-- starts, ends or leaves the queue, also after a restart.
-- SQLite cannot change a CHECK in place, so host_task_runs is rebuilt with the same columns, rows, ids and indexes.
-- No table references host_task_runs, so dropping it cascades nothing.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
CREATE TEMP TABLE host_task_runs_seq_0085 AS SELECT name, seq FROM sqlite_sequence WHERE name = 'host_task_runs';

CREATE TABLE host_task_runs_0085 (
    id               INTEGER PRIMARY KEY AUTOINCREMENT,
    task_id          INTEGER NULL REFERENCES host_tasks(id) ON DELETE SET NULL,
    team_id          INTEGER NOT NULL,
    task_name        TEXT    NOT NULL,
    repo_path        TEXT    NOT NULL,
    ask_id           INTEGER NULL,
    requested_by     TEXT    NULL,
    started_at       TEXT    NOT NULL,
    ended_at         TEXT    NULL,
    commit_sha       TEXT    NULL,
    head_after       TEXT    NULL,
    definition_hash  TEXT    NULL,
    files_hash       TEXT    NULL,
    program_resolved TEXT    NULL,
    exit_code        INTEGER NULL,
    timed_out        INTEGER NOT NULL DEFAULT 0,
    killed_by        TEXT    NULL CHECK (killed_by IS NULL OR killed_by IN ('timeout', 'app-exit', 'person')),
    output_bytes     INTEGER NULL,
    truncated        INTEGER NOT NULL DEFAULT 0,
    log_path         TEXT    NULL,
    log_sha256       TEXT    NULL,
    dirty_after      INTEGER NULL,
    missing_env      TEXT    NULL,
    state            TEXT    NOT NULL CHECK (state IN ('queued', 'running', 'done', 'interrupted', 'refused', 'not-run')),
    via              TEXT    NULL,
    user_name        TEXT    NULL,
    waits_for_run_id INTEGER NULL,
    not_run_reason   TEXT    NULL,
    deliverable      INTEGER NULL,
    causation_seq    INTEGER NULL
) STRICT;
INSERT INTO host_task_runs_0085 (id, task_id, team_id, task_name, repo_path, ask_id, requested_by, started_at, ended_at, commit_sha, head_after,
                                 definition_hash, files_hash, program_resolved, exit_code, timed_out, killed_by, output_bytes, truncated, log_path,
                                 log_sha256, dirty_after, missing_env, state, via, user_name)
    SELECT id, task_id, team_id, task_name, repo_path, ask_id, requested_by, started_at, ended_at, commit_sha, head_after,
           definition_hash, files_hash, program_resolved, exit_code, timed_out, killed_by, output_bytes, truncated, log_path,
           log_sha256, dirty_after, missing_env, state, via, user_name
      FROM host_task_runs;
DROP TABLE host_task_runs;
ALTER TABLE host_task_runs_0085 RENAME TO host_task_runs;
CREATE INDEX ix_host_task_runs_task ON host_task_runs(task_id, id);
CREATE INDEX ix_host_task_runs_running ON host_task_runs(state) WHERE state = 'running';
CREATE INDEX ix_host_task_runs_queued ON host_task_runs(state, id) WHERE state = 'queued';

-- Ids are never reused: the AUTOINCREMENT counter stays where it was.
DELETE FROM sqlite_sequence WHERE name = 'host_task_runs';
INSERT INTO sqlite_sequence (name, seq) SELECT name, seq FROM host_task_runs_seq_0085;
DROP TABLE host_task_runs_seq_0085;
