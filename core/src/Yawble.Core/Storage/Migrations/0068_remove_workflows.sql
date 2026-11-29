-- yawble:foreign-keys-off
-- 0068 workflows are removed: scripts do their work. Every workflow member goes, with what addresses it; the workflow
-- and schema tables are dropped; members and run_records are rebuilt without the workflow columns and kinds (SQLite's
-- 12-step change: the migrator runs this file with foreign keys off and checks them before it commits); the stored
-- kinds and keys that scripts share are rewritten. Messages, trails and audit rows are history and stay as written.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

-- The workflow members, as member removal clears one (foreign keys are off here, so nothing cascades): its waiting
-- asks are closed, and its subscriptions, cursor, pending deliveries, queue entry, runs, sessions, wakes, clones,
-- settings, policy and triggers are deleted. Its messages stay in the log.
CREATE TEMP TABLE gone_0068 AS
    SELECT m.id AS id, m.team_id AS team_id, m.name AS name, t.name || '/' || m.name AS qualified
    FROM members m JOIN teams t ON t.id = m.team_id WHERE m.kind = 'workflow';

UPDATE network_asks SET state = 'closed', decided_via = 'host', decided_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now'),
        note = 'closed: ' || substr(member, instr(member, '/') + 1) || ' was removed from the team'
    WHERE state = 'pending' AND (member_id IN (SELECT id FROM gone_0068)
        OR (member_id IS NULL AND EXISTS (SELECT 1 FROM gone_0068 g WHERE g.team_id = network_asks.team_id AND g.qualified = network_asks.member COLLATE NOCASE)));
UPDATE folder_asks SET state = 'closed', decided_via = 'host', decided_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now'),
        note = 'closed: the member was removed from the team'
    WHERE state = 'pending' AND member_id IN (SELECT id FROM gone_0068);
DELETE FROM subscriptions WHERE subscriber IN (SELECT qualified FROM gone_0068);
DELETE FROM cursors WHERE subscriber IN (SELECT qualified FROM gone_0068);
DELETE FROM pending_deliveries WHERE subscriber IN (SELECT qualified FROM gone_0068);
DELETE FROM run_queue WHERE member_id IN (SELECT id FROM gone_0068);
DELETE FROM runs WHERE member_id IN (SELECT id FROM gone_0068);
DELETE FROM sessions WHERE member_id IN (SELECT id FROM gone_0068);
DELETE FROM wakes WHERE member_id IN (SELECT id FROM gone_0068);
DELETE FROM member_clones WHERE member_id IN (SELECT id FROM gone_0068);
DELETE FROM member_extra_clones WHERE member_id IN (SELECT id FROM gone_0068);
DELETE FROM member_settings WHERE member_id IN (SELECT id FROM gone_0068);
DELETE FROM member_policy WHERE member_id IN (SELECT id FROM gone_0068);
DELETE FROM triggers WHERE member_id IN (SELECT id FROM gone_0068);
DELETE FROM members WHERE id IN (SELECT id FROM gone_0068);
DROP TABLE gone_0068;

-- The workflow library, the schema library, the workflow members' saved state and the workflow runs.
DROP TABLE workflow_run_steps;
DROP TABLE workflow_runs;
DROP TABLE workflow_member_state;
DROP TABLE workflow_versions;
DROP TABLE schema_versions;
DROP TABLE schemas;

-- Ids are never reused: the AUTOINCREMENT counters of the rebuilt tables are kept aside and put back.
CREATE TEMP TABLE seq_0068 AS SELECT name, seq FROM sqlite_sequence WHERE name IN ('members', 'run_records');

-- members: without workflow_id, workflow_version, bindings, workflow_timeout_min and workflow_max_tells; a member is
-- an agent or a script's member. settings holds a script's setting values.
CREATE TABLE members_0068 (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    team_id      INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    name         TEXT    NOT NULL COLLATE NOCASE,
    role         TEXT    NOT NULL CHECK (role IN ('manager', 'member')),
    cli          TEXT    NOT NULL DEFAULT 'claude',
    instructions TEXT    NOT NULL DEFAULT '',
    created_at   TEXT    NOT NULL,
    given_name   TEXT    NULL,
    kind         TEXT    NOT NULL DEFAULT 'agent' CHECK (kind IN ('agent', 'script')),
    settings     TEXT    NULL,
    hire_role    TEXT    NULL,
    UNIQUE (team_id, name)
) STRICT;
INSERT INTO members_0068 (id, team_id, name, role, cli, instructions, created_at, given_name, kind, settings, hire_role)
    SELECT id, team_id, name, role, cli, instructions, created_at, given_name, kind, settings, hire_role FROM members;
DROP TABLE members;
ALTER TABLE members_0068 RENAME TO members;
CREATE UNIQUE INDEX ux_members_manager ON members(team_id) WHERE role = 'manager';

-- No member names a workflow any more: the library goes.
DROP TABLE workflows;

-- run_records: rebuilt for its CHECK. Only workflow runs wrote the kind 'workflow' (a script's run is a sandboxed
-- headless run); those rows stay, as headless runs, with the cli and backend they were written with.
CREATE TABLE run_records_0068 (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    run_key         TEXT    NOT NULL UNIQUE,
    bus_run_id      INTEGER NULL,
    team            TEXT    NOT NULL,
    member          TEXT    NOT NULL,
    cli             TEXT    NOT NULL,
    kind            TEXT    NOT NULL CHECK (kind IN ('headless', 'interactive')),
    backend         TEXT    NOT NULL,
    sandbox_pid     INTEGER NULL,
    end_class       TEXT    NULL,
    exit_code       INTEGER NULL,
    sandbox_timed_out   INTEGER NOT NULL DEFAULT 0,
    kill_latency_ms INTEGER NULL,
    tree_survived   INTEGER NOT NULL DEFAULT 0,
    duration_ms     INTEGER NULL,
    reason          TEXT    NULL,
    guardrails      TEXT    NOT NULL DEFAULT '[]',
    started_at      TEXT    NOT NULL,
    ended_at        TEXT    NULL,
    via             TEXT    NULL,
    user_name       TEXT    NULL,
    agent           TEXT    NULL,
    model           TEXT    NULL,
    model_source    TEXT    NULL,
    cli_version     TEXT    NULL,
    argv            TEXT    NULL,
    base_commit     TEXT    NULL
) STRICT;
INSERT INTO run_records_0068 (id, run_key, bus_run_id, team, member, cli, kind, backend, sandbox_pid, end_class, exit_code, sandbox_timed_out, kill_latency_ms, tree_survived, duration_ms, reason, guardrails, started_at, ended_at, via, user_name, agent, model, model_source, cli_version, argv, base_commit)
    SELECT id, run_key, bus_run_id, team, member, cli, CASE kind WHEN 'workflow' THEN 'headless' ELSE kind END, backend, sandbox_pid, end_class, exit_code, sandbox_timed_out, kill_latency_ms, tree_survived, duration_ms, reason, guardrails, started_at, ended_at, via, user_name, agent, model, model_source, cli_version, argv, base_commit FROM run_records;
DROP TABLE run_records;
ALTER TABLE run_records_0068 RENAME TO run_records;
CREATE INDEX ix_run_records_member ON run_records(team, member, id);
CREATE INDEX ix_run_records_started ON run_records(started_at);

DELETE FROM sqlite_sequence WHERE name IN (SELECT name FROM seq_0068);
INSERT INTO sqlite_sequence (name, seq) SELECT name, seq FROM seq_0068;
DROP TABLE seq_0068;

-- The Tool calls log: an integration call outside an agent's run is a script's (via 'script'), and its args name the
-- script run ("script run 12"; a folded row of mailbox lists "script runs 3 to 9").
UPDATE integration_calls SET args = replace(replace(replace(args, '"workflow runs script run ', '"script runs '), ' to script run ', ' to '), '"workflow run script run ', '"script run ')
    WHERE via = 'workflow' AND args LIKE '%workflow run% script run %';
UPDATE integration_calls SET args = replace(replace(args, '"workflow runs ', '"script runs '), '"workflow run ', '"script run ')
    WHERE via = 'workflow' AND args LIKE '%"workflow run%';
UPDATE integration_calls SET via = 'script' WHERE via = 'workflow';

-- Settings > Scripts: whether a script's tell may go to another team keeps the person's stored value under its key.
-- The other workflows.* keys (the workflow members' waiting folder fires) go.
DELETE FROM app_defaults WHERE key = 'scripts.tellOtherTeams' AND EXISTS (SELECT 1 FROM app_defaults WHERE key = 'workflows.tellOtherTeams');
UPDATE app_defaults SET key = 'scripts.tellOtherTeams' WHERE key = 'workflows.tellOtherTeams';
DELETE FROM app_defaults WHERE key LIKE 'workflows.%';
